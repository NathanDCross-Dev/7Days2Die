using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace NdcServerCore
{
    public sealed class NdcServerCoreMod : IModApi
    {
        private static string _modFolder = string.Empty;
        private static string _scoreboardMessageId = string.Empty;
        private static DateTimeOffset _nextMaintenanceUtc = DateTimeOffset.MinValue;
        private static readonly Dictionary<string, DateTimeOffset> SessionStartUtc =
            new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

        public void InitMod(Mod _modInstance)
        {
            _modFolder = _modInstance != null ? _modInstance.Path : AppDomain.CurrentDomain.BaseDirectory;
            string dataFolder = Path.Combine(_modFolder, "Data");
            TurnedBackpackHijack.Initialize(dataFolder);
            LoadWebhookConfig(dataFolder);

            ModEvents.ChatMessage.RegisterHandler(OnChatMessage);
            ModEvents.PlayerSpawnedInWorld.RegisterHandler(OnPlayerSpawnedInWorld);
            ModEvents.PlayerDisconnected.RegisterHandler(OnPlayerDisconnected);
            ModEvents.EntityKilled.RegisterHandler(OnEntityKilled);
            ModEvents.GameUpdate.RegisterHandler(OnGameUpdate);
            ModEvents.GameShutdown.RegisterHandler(OnGameShutdown);

            var harmony = new Harmony("com.ndc.servercore");
            harmony.PatchAll(Assembly.GetExecutingAssembly());
            Debug.Log("[NDC_ServerCore] Initialized.");
        }

        private static void OnEntityKilled(ref ModEvents.SEntityKilledData _data)
        {
            World world = GameManager.Instance != null ? GameManager.Instance.World : null;
            if (world == null || _data.KilledEntitiy == null) return;

            EntityPlayer victim = _data.KilledEntitiy as EntityPlayer;
            if (victim != null)
            {
                Debug.Log("[NDC_ServerCore] ModEvents.EntityKilled fired for player " + victim.EntityName);
                PatchEntityAliveDeath.HandlePlayerDeath(world, victim);
                return;
            }

            EntityPlayer killer = _data.KillingEntity as EntityPlayer;
            if (killer != null && killer.Buffs != null)
            {
                string killedClass = EntityClass.GetEntityClassName(_data.KilledEntitiy.entityClass) ?? string.Empty;
                string tierCvar = GetTurnedTierCvar(killedClass);
                if (!string.IsNullOrEmpty(tierCvar))
                {
                    killer.Buffs.SetCustomVar("ndcSelfHuntCount", killer.Buffs.GetCustomVar("ndcSelfHuntCount") + 1f);
                    killer.Buffs.SetCustomVar(tierCvar, killer.Buffs.GetCustomVar(tierCvar) + 1f);
                }
            }
        }

        private static void LoadWebhookConfig(string dataFolder)
        {
            string cfgPath = Path.Combine(dataFolder, "ndc_webhook.txt");
            if (!File.Exists(cfgPath)) return;

            string[] lines = File.ReadAllLines(cfgPath, Encoding.UTF8);
            if (lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0]))
            {
                TurnedIntegrationHooks.ConfigureDiscordWebhook(lines[0].Trim());
            }
            if (lines.Length > 1 && !string.IsNullOrWhiteSpace(lines[1]))
            {
                _scoreboardMessageId = lines[1].Trim();
            }
        }

        private static ModEvents.EModEventResult OnChatMessage(ref ModEvents.SChatMessageData _data)
        {
            if (_data.ChatType != EChatType.Global) return ModEvents.EModEventResult.Continue;
            if (string.IsNullOrWhiteSpace(_data.Message)) return ModEvents.EModEventResult.Continue;
            TurnedIntegrationHooks.EnqueueGlobalChat(_data.MainName, _data.Message);
            return ModEvents.EModEventResult.Continue;
        }

        private static void OnPlayerSpawnedInWorld(ref ModEvents.SPlayerSpawnedInWorldData _data)
        {
            World world = GameManager.Instance != null ? GameManager.Instance.World : null;
            if (world == null || _data.ClientInfo == null) return;

            EntityPlayer player = world.GetEntity(_data.EntityId) as EntityPlayer;
            if (player == null) return;

            string playerId = GetPlayerKey(_data.ClientInfo, player);
            SessionStartUtc[playerId] = DateTimeOffset.UtcNow;
            TurnedRivalSpawner.RespawnPendingRivalsNearVictim(world, player, playerId);
        }

        private static void OnPlayerDisconnected(ref ModEvents.SPlayerDisconnectedData _data)
        {
            if (_data.ClientInfo == null) return;
            string key = _data.ClientInfo.InternalId != null
                ? _data.ClientInfo.InternalId.CombinedString
                : _data.ClientInfo.playerName ?? string.Empty;
            SessionStartUtc.Remove(key);
        }

        private static void OnGameUpdate(ref ModEvents.SGameUpdateData _data)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_nextMaintenanceUtc > now) return;
            _nextMaintenanceUtc = now.AddSeconds(1.0);

            World world = GameManager.Instance != null ? GameManager.Instance.World : null;
            if (world == null || world.Players == null) return;

            List<EntityPlayer> players = world.Players.list;
            for (int i = 0; players.Count > i; i++)
            {
                EntityPlayer p = players[i];
                if (p == null || p.IsDead() || p.Buffs == null) continue;

                PlayerDeathContext snap = TurnedVariantRouter.GetOrCreateContext(p.entityId);
                float liveInf = Math.Max(
                    p.Buffs.GetCustomVar("infectionCounter"),
                    p.Buffs.GetCustomVar("$infectionCounter"));
                if (!(liveInf > 0f))
                {
                    if (p.Buffs.HasBuff("buffInfection04")) liveInf = TurnedVariantRouter.Infection100Threshold;
                    else if (p.Buffs.HasBuff("buffInfection03Untreated") || p.Buffs.HasBuff("buffInfection03GetBetter")) liveInf = 18000f;
                    else if (p.Buffs.HasBuff("buffInfection02Untreated") || p.Buffs.HasBuff("buffInfection02GetBetter")) liveInf = 10000f;
                    else if (p.Buffs.HasBuff(TurnedVariantRouter.BiohazardInfectionBuff)) liveInf = 10000f;
                    else if (p.Buffs.HasBuff("buffInfectionMain")
                             || p.Buffs.HasBuff("buffInfection01Untreated")
                             || p.Buffs.HasBuff("buffInfection01GetBetter")) liveInf = 2500f;
                }
                if (liveInf > 0f) snap.LastKnownInfection = Math.Max(snap.LastKnownInfection, liveInf);

                TurnedVariantRouter.SnapshotActiveBuffs(p, now);

                if (p.Buffs.HasBuff("buffNdcPetWhistle"))
                {
                    p.Buffs.RemoveBuff("buffNdcPetWhistle");
                    TurnedIntegrationHooks.SummonOrRallyPetZombie(world, p, "animalZombieDog", p.EntityName + "'s Hound");
                }
            }

            TurnedBackpackHijack.DropExpiredOrphans(world, 1800);
            if (!string.IsNullOrEmpty(_scoreboardMessageId) && (now.Second % 30) == 0)
            {
                TurnedIntegrationHooks.EnqueueScoreboardPatch(_scoreboardMessageId, BuildScoreboardText(players, now));
            }
        }
        private static void OnGameShutdown(ref ModEvents.SGameShutdownData _data)
        {
            TurnedIntegrationHooks.Shutdown();
        }

        private static string BuildScoreboardText(List<EntityPlayer> players, DateTimeOffset now)
        {
            var sb = new StringBuilder();
            sb.Append("**Woodbury News Radio — Live Survivors (").Append(players.Count).Append(")**\n");
            for (int i = 0; players.Count > i; i++)
            {
                EntityPlayer p = players[i];
                if (p == null) continue;
                ClientInfo ci = ConnectionManager.Instance != null
                    ? ConnectionManager.Instance.Clients.ForEntityId(p.entityId)
                    : null;
                string key = GetPlayerKey(ci, p);
                int mins = SessionStartUtc.TryGetValue(key, out DateTimeOffset started)
                    ? (int)Math.Max(0.0, (now - started).TotalMinutes)
                    : 0;
                float banditKills = p.Buffs != null ? p.Buffs.GetCustomVar("ndcBanditKills") : 0f;
                sb.Append("- ").Append(p.EntityName)
                  .Append(" | Z: ").Append(p.KilledZombies)
                  .Append(" | B: ").Append((int)banditKills)
                  .Append(" | P: ").Append(p.KilledPlayers)
                  .Append(" | D: ").Append(p.Died)
                  .Append(" | Session: ").Append(mins).Append("m\n");
            }
            return sb.ToString().TrimEnd();
        }

        internal static string GetPlayerKey(ClientInfo ci, EntityPlayer player)
        {
            if (ci != null && ci.InternalId != null && !string.IsNullOrEmpty(ci.InternalId.CombinedString))
            {
                return ci.InternalId.CombinedString;
            }
            return player != null ? "ent_" + player.entityId : "unknown";
        }

        private static string GetTurnedTierCvar(string className)
        {
            if (string.IsNullOrEmpty(className)) return string.Empty;
            if (className == "ndcLycan" || className == "ndcMummy") return "ndcHuntTierLegendary";
            if (!className.StartsWith("ndcTurned", StringComparison.Ordinal)) return string.Empty;

            switch (className)
            {
                case "ndcTurnedUnfortunateLady":
                case "ndcTurnedUnluckyLady":
                case "ndcTurnedShamblingLady":
                case "ndcTurnedBloatedCorpse":
                case "ndcTurnedUnluckyMan":
                case "ndcTurnedShamblingMan":
                case "ndcTurnedUnfortunateMan":
                case "ndcTurnedRottingMan":
                case "ndcTurnedDessicatedMan":
                    return "ndcHuntTierGeneric";

                case "ndcTurnedMrJerky":
                case "ndcTurnedJoeSwanson":
                case "ndcTurnedDehydratedDave":
                case "ndcTurnedNuclearWorker":
                case "ndcTurnedFatPhil":
                case "ndcTurnedThirstyBertha":
                    return "ndcHuntTierAdvanced";

                case "ndcTurnedCdcAgent":
                case "ndcTurnedJesseWhite":
                case "ndcTurnedWalterPinkerton":
                case "ndcTurnedDrunkDaisy":
                case "ndcTurnedPaulBunyan":
                    return "ndcHuntTierElite";

                case "ndcTurnedSlenderminSecond":
                case "ndcTurnedSlenderminFirst":
                case "ndcTurnedMrKoolaid":
                case "ndcTurnedSadSally":
                case "ndcTurnedPeteyParker":
                case "ndcTurnedGaiToni":
                case "ndcTurnedHerobrine":
                case "ndcTurnedUnionWorker":
                    return "ndcHuntTierSpecialized";

                default:
                    return "ndcHuntTierLocation";
            }
        }
    }
    [HarmonyPatch(typeof(EntityAlive), "DamageEntity")]
    internal static class PatchEntityAliveDamage
    {
        private static void Prefix(EntityAlive __instance, DamageSource _damageSource)
        {
            EntityPlayer player = __instance as EntityPlayer;
            if (player == null || _damageSource == null) return;

            World world = GameManager.Instance != null ? GameManager.Instance.World : null;
            Entity attacker = world != null ? world.GetEntity(_damageSource.getEntityId()) : null;
            var wrapper = new DamageResponse { Source = _damageSource };
            TurnedVariantRouter.RecordDamage(player, wrapper, attacker);
        }
    }

    [HarmonyPatch(typeof(EntityAlive), "OnEntityDeath")]
    internal static class PatchEntityAliveDeath
    {
        private static readonly Dictionary<int, DateTimeOffset> LastHandledDeathUtc =
            new Dictionary<int, DateTimeOffset>();

        private static void Prefix(EntityAlive __instance)
        {
            World world = GameManager.Instance != null ? GameManager.Instance.World : null;
            if (__instance == null || world == null) return;

            EntityPlayer victim = __instance as EntityPlayer;
            if (victim != null)
            {
                HandlePlayerDeath(world, victim);
                return;
            }

            TurnedBackpackHijack.DropStashOnZombieDeath(__instance, world);
            TurnedRivalSpawner.HandleTrackedEntityRemoved(__instance, true);
        }

        internal static void HandlePlayerDeath(World world, EntityPlayer victim)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (LastHandledDeathUtc.TryGetValue(victim.entityId, out DateTimeOffset lastUtc)
                && 4.0 >= (now - lastUtc).TotalSeconds)
            {
                return;
            }
            LastHandledDeathUtc[victim.entityId] = now;

            ClientInfo ci = ConnectionManager.Instance != null
                ? ConnectionManager.Instance.Clients.ForEntityId(victim.entityId)
                : null;
            string victimId = NdcServerCoreMod.GetPlayerKey(ci, victim);
            TurnedVariantSelection pick = TurnedVariantRouter.ResolveOnDeath(victim, world);
            if (pick != null)
            {
                PatchSuppressTurnedBackpack.MarkTurned(victim.entityId);
                Debug.Log("[NDC_ServerCore] Spawning Turned Survivor: " + pick.DisplayName + " (" + pick.EntityClassName + ") tier=" + pick.Tier);
                if (victim.Buffs != null)
                {
                    float turned = victim.Buffs.GetCustomVar("ndcTurnedCount");
                    victim.Buffs.SetCustomVar("ndcTurnedCount", turned + 1f);
                }

                string rivalKey = TurnedRivalSpawner.BuildRivalKey(victimId, pick.EntityClassName);
                HijackedBackpackRecord stash = TurnedBackpackHijack.CaptureAndClearPlayerInventory(
                    victim, victimId, rivalKey, 1, pick.DisplayName);
                EntityAlive spawnedTurned = TurnedRivalSpawner.SpawnTurnedSurvivor(world, victim, victimId, pick, stash);
                PatchSuppressTurnedBackpack.MarkTurned(victim.entityId, spawnedTurned);
                string hazard = TurnedIntegrationHooks.ConsumeLastHazardTag(victim.entityId);
                TurnedIntegrationHooks.EnqueueTurnedEvent(victim.EntityName, pick, hazard);
                return;
            }

            PlayerDeathContext ctx = TurnedVariantRouter.GetOrCreateContext(victim.entityId);
            if (!string.IsNullOrEmpty(ctx.LastAttackerClass))
            {
                List<Entity> all = world.Entities.list;
                for (int i = all.Count - 1; i >= 0; i--)
                {
                    EntityAlive candidate = all[i] as EntityAlive;
                    if (candidate == null || candidate.IsDead() || candidate is EntityPlayer) continue;
                    string cName = EntityClass.GetEntityClassName(candidate.entityClass) ?? string.Empty;
                    if (!cName.Equals(ctx.LastAttackerClass, StringComparison.OrdinalIgnoreCase)) continue;
                    if (36f >= (candidate.position - victim.position).sqrMagnitude)
                    {
                        HijackedBackpackRecord rivalStash = TurnedBackpackHijack.CaptureAndClearPlayerInventory(
                            victim, victimId, string.Empty, 1, candidate.EntityName);
                        TurnedRivalSpawner.PromoteEnemyKillerToRival(world, victim, victimId, candidate, rivalStash);
                        break;
                    }
                }
            }
        }
    }

    [HarmonyPatch(typeof(EntityAlive), "OnEntityUnload")]
    internal static class PatchEntityAliveUnload
    {
        private static void Prefix(EntityAlive __instance)
        {
            if (__instance == null || __instance.IsDead()) return;
            TurnedBackpackHijack.MarkZombieUnloadedOrDespawned(__instance.entityId, __instance.position);
            TurnedRivalSpawner.HandleTrackedEntityRemoved(__instance, false);
        }
    }

    [HarmonyPatch(typeof(World), "SpawnEntityInWorld")]
    internal static class PatchSuppressTurnedBackpack
    {
        private static readonly Dictionary<int, EntityAlive> LastTurnedZombieByPlayerEntityId =
            new Dictionary<int, EntityAlive>();
        private static readonly Dictionary<int, DateTimeOffset> LastTurnedByPlayerEntityId =
            new Dictionary<int, DateTimeOffset>();

        public static void MarkTurned(int playerEntityId, EntityAlive zombie = null)
        {
            LastTurnedByPlayerEntityId[playerEntityId] = DateTimeOffset.UtcNow;
            if (zombie != null)
                LastTurnedZombieByPlayerEntityId[playerEntityId] = zombie;
        }

        private static int ReadOwnerEntityId(EntityBackpack bag)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            string[] names = { "belongsPlayerId", "RefPlayerId", "playerId", "ownerId" };
            Type cur = bag.GetType();
            while (cur != null)
            {
                for (int i = 0; names.Length > i; i++)
                {
                    FieldInfo f = cur.GetField(names[i], flags | BindingFlags.DeclaredOnly);
                    if (f != null && f.GetValue(bag) is int fv) return fv;
                    PropertyInfo p = cur.GetProperty(names[i], flags | BindingFlags.DeclaredOnly);
                    if (p != null && p.CanRead && p.GetValue(bag) is int pv) return pv;
                }
                cur = cur.BaseType;
            }
            return -1;
        }

        private static bool Prefix(Entity _entity)
        {
            EntityBackpack bag = _entity as EntityBackpack;
            if (bag == null) return true;

            int ownerEntityId = ReadOwnerEntityId(bag);
            if (0 >= ownerEntityId) return true;

            PlayerDeathContext ctx = TurnedVariantRouter.GetOrCreateContext(ownerEntityId);
            bool recentlyTurned = LastTurnedByPlayerEntityId.TryGetValue(ownerEntityId, out DateTimeOffset turnedAt)
                                  && 15.0 >= (DateTimeOffset.UtcNow - turnedAt).TotalSeconds;
            if (!recentlyTurned && !(ctx.LastKnownInfection > 0f)) return true;

            LastTurnedZombieByPlayerEntityId.TryGetValue(ownerEntityId, out EntityAlive turnedZombie);
            HijackedBackpackRecord absorbed = TurnedBackpackHijack.AbsorbEntityBackpack(bag, ownerEntityId, turnedZombie);
            int itemCount = absorbed != null ? absorbed.Items.Count : 0;
            if (itemCount == 0)
            {
                Debug.Log("[NDC_ServerCore] EntityBackpack had 0 readable stacks for player entityId=" + ownerEntityId + "; letting vanilla backpack spawn.");
                return true;
            }
            Debug.Log("[NDC_ServerCore] Absorbed EntityBackpack (" + itemCount + " stacks) onto Turned zombie for player entityId=" + ownerEntityId);
            return false;
        }
    }
}