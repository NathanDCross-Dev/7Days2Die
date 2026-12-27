using System;
using System.Collections.Generic;
using UnityEngine;

namespace NdcServerCore
{
    public sealed class TrackedRivalState
    {
        public string RivalKey = string.Empty;
        public string VictimPlayerId = string.Empty;
        public string EntityClassName = "zombieBoe";
        public string DisplayName = "Turned Survivor";
        public int Tier = 1;
        public int ActiveEntityId = -1;
        public bool PendingRespawnNearVictim;
        public long LastSpawnUtcUnix;
    }

    public static class TurnedRivalSpawner
    {
        public const double SpawnDebounceSeconds = 4.0;
        public const int MaxActivePerPlayer = 3;
        public const float MinSpawnRadius = 0.0f;
        public const float MaxSpawnRadius = 1.5f;

        private static readonly object SyncRoot = new object();
        private static readonly System.Random Rng = new System.Random();

        private static readonly Dictionary<string, DateTimeOffset> LastSpawnUtcByPlayer =
            new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, TrackedRivalState> RivalsByKey =
            new Dictionary<string, TrackedRivalState>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<int, string> RivalKeyByEntityId =
            new Dictionary<int, string>();

        private static readonly Dictionary<string, List<int>> ActiveEntityIdsByPlayer =
            new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        public static string BuildRivalKey(string victimPlayerId, string killerClassName)
        {
            string victim = string.IsNullOrEmpty(victimPlayerId) ? "unknown" : victimPlayerId;
            string killer = string.IsNullOrEmpty(killerClassName) ? "zombieBoe" : killerClassName;
            return victim + "::" + killer;
        }

        public static EntityAlive SpawnTurnedSurvivor(
            World world,
            EntityPlayer victim,
            string victimPlayerId,
            TurnedVariantSelection selection,
            HijackedBackpackRecord capturedStash)
        {
            if (world == null || victim == null || selection == null) return null;
            if (!CanSpawnForPlayer(world, victimPlayerId)) return null;

            string rivalKey = BuildRivalKey(victimPlayerId, selection.EntityClassName);
            int tier = UpsertRivalTier(rivalKey, victimPlayerId, selection.EntityClassName, selection.DisplayName);

            Vector3 spawnPos = PickDirectOffsetPosition(world, victim.position, MinSpawnRadius, MaxSpawnRadius);
            EntityAlive spawned = SpawnUnblockedEntity(
                world,
                selection.EntityClassName,
                selection.FallbackEntityClassName,
                spawnPos,
                selection.DisplayName,
                tier);

            if (spawned == null) return null;

            RegisterActiveSpawn(victimPlayerId, rivalKey, spawned.entityId);

            if (capturedStash != null)
            {
                TurnedBackpackHijack.BindToSpawnedZombie(capturedStash, spawned);
            }

            return spawned;
        }

        public static TrackedRivalState PromoteEnemyKillerToRival(
            World world,
            EntityPlayer victim,
            string victimPlayerId,
            EntityAlive enemyKiller,
            HijackedBackpackRecord capturedStash)
        {
            if (world == null || victim == null || enemyKiller == null) return null;

            string className = EntityClass.GetEntityClassName(enemyKiller.entityClass) ?? "zombieBoe";
            string displayName = string.IsNullOrEmpty(enemyKiller.EntityName) ? className : enemyKiller.EntityName;
            string rivalKey = BuildRivalKey(victimPlayerId, className);
            int tier = UpsertRivalTier(rivalKey, victimPlayerId, className, displayName);

            lock (SyncRoot)
            {
                if (RivalKeyByEntityId.ContainsKey(enemyKiller.entityId))
                {
                    RivalKeyByEntityId.Remove(enemyKiller.entityId);
                }

                TrackedRivalState state = RivalsByKey[rivalKey];
                state.ActiveEntityId = -1;
                state.PendingRespawnNearVictim = true;
            }

            if (capturedStash != null)
            {
                capturedStash.RivalKey = rivalKey;
                capturedStash.RivalTier = tier;
            }

            world.RemoveEntity(enemyKiller.entityId, EnumRemoveEntityReason.Despawned);

            lock (SyncRoot)
            {
                return RivalsByKey[rivalKey];
            }
        }
        public static int RespawnPendingRivalsNearVictim(
            World world,
            EntityPlayer victim,
            string victimPlayerId)
        {
            if (world == null || victim == null || string.IsNullOrEmpty(victimPlayerId)) return 0;

            var pending = new List<TrackedRivalState>();
            lock (SyncRoot)
            {
                foreach (TrackedRivalState state in RivalsByKey.Values)
                {
                    if (state.PendingRespawnNearVictim
                        && state.VictimPlayerId.Equals(victimPlayerId, StringComparison.OrdinalIgnoreCase))
                    {
                        pending.Add(state);
                    }
                }
            }

            int spawnedCount = 0;
            for (int i = 0; pending.Count > i; i++)
            {
                TrackedRivalState state = pending[i];
                if (!CanSpawnForPlayer(world, victimPlayerId)) break;

                Vector3 spawnPos = PickDirectOffsetPosition(world, victim.position, MinSpawnRadius, MaxSpawnRadius);
                EntityAlive spawned = SpawnUnblockedEntity(
                    world,
                    state.EntityClassName,
                    "zombieBoe",
                    spawnPos,
                    state.DisplayName,
                    state.Tier);

                if (spawned == null) continue;

                lock (SyncRoot)
                {
                    state.PendingRespawnNearVictim = false;
                }

                RegisterActiveSpawn(victimPlayerId, state.RivalKey, spawned.entityId);

                if (TurnedBackpackHijack.TryTakeOrphanForRival(state.RivalKey, out HijackedBackpackRecord orphan))
                {
                    TurnedBackpackHijack.BindToSpawnedZombie(orphan, spawned);
                }

                spawnedCount++;
            }

            return spawnedCount;
        }

        public static void HandleTrackedEntityRemoved(EntityAlive entity, bool killed)
        {
            if (entity == null) return;

            lock (SyncRoot)
            {
                if (!RivalKeyByEntityId.TryGetValue(entity.entityId, out string rivalKey)) return;
                RivalKeyByEntityId.Remove(entity.entityId);

                if (RivalsByKey.TryGetValue(rivalKey, out TrackedRivalState state))
                {
                    state.ActiveEntityId = -1;
                    state.PendingRespawnNearVictim = !killed;

                    if (ActiveEntityIdsByPlayer.TryGetValue(state.VictimPlayerId, out List<int> list))
                    {
                        list.Remove(entity.entityId);
                    }
                }
            }
        }
        private static bool CanSpawnForPlayer(World world, string victimPlayerId)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            lock (SyncRoot)
            {
                if (LastSpawnUtcByPlayer.TryGetValue(victimPlayerId, out DateTimeOffset lastUtc))
                {
                    if (SpawnDebounceSeconds > (now - lastUtc).TotalSeconds)
                    {
                        return false;
                    }
                }

                if (ActiveEntityIdsByPlayer.TryGetValue(victimPlayerId, out List<int> active))
                {
                    for (int i = active.Count - 1; i >= 0; i--)
                    {
                        Entity existing = world.GetEntity(active[i]);
                        if (existing == null || existing.IsDead())
                        {
                            active.RemoveAt(i);
                        }
                    }

                    if (active.Count >= MaxActivePerPlayer)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static int UpsertRivalTier(
            string rivalKey,
            string victimPlayerId,
            string entityClassName,
            string displayName)
        {
            lock (SyncRoot)
            {
                if (!RivalsByKey.TryGetValue(rivalKey, out TrackedRivalState state))
                {
                    state = new TrackedRivalState
                    {
                        RivalKey = rivalKey,
                        VictimPlayerId = victimPlayerId ?? string.Empty,
                        EntityClassName = entityClassName ?? "zombieBoe",
                        DisplayName = displayName ?? "Turned Survivor",
                        Tier = 1
                    };
                    RivalsByKey[rivalKey] = state;
                    return state.Tier;
                }

                state.Tier = Math.Min(5, state.Tier + 1);
                state.EntityClassName = entityClassName ?? state.EntityClassName;
                state.DisplayName = displayName ?? state.DisplayName;
                return state.Tier;
            }
        }

        private static void RegisterActiveSpawn(string victimPlayerId, string rivalKey, int entityId)
        {
            lock (SyncRoot)
            {
                LastSpawnUtcByPlayer[victimPlayerId] = DateTimeOffset.UtcNow;
                RivalKeyByEntityId[entityId] = rivalKey;

                if (RivalsByKey.TryGetValue(rivalKey, out TrackedRivalState state))
                {
                    state.ActiveEntityId = entityId;
                    state.LastSpawnUtcUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }

                if (!ActiveEntityIdsByPlayer.TryGetValue(victimPlayerId, out List<int> active))
                {
                    active = new List<int>();
                    ActiveEntityIdsByPlayer[victimPlayerId] = active;
                }

                if (!active.Contains(entityId))
                {
                    active.Add(entityId);
                }
            }
        }

                private static EntityAlive SpawnUnblockedEntity(
            World world,
            string primaryClass,
            string fallbackClass,
            Vector3 spawnPos,
            string displayName,
            int tier)
        {
            int primaryId = EntityClass.FromString(primaryClass);
            int fallbackId = EntityClass.FromString(fallbackClass);
            int classId = EntityClass.list.ContainsKey(primaryId) ? primaryId : fallbackId;

            Entity created = EntityFactory.CreateEntity(classId, spawnPos);
            EntityAlive alive = created as EntityAlive;
            if (alive == null) return null;

            alive.bIsChunkObserver = false;
            alive.SetEntityName(displayName);
            world.SpawnEntityInWorld(alive);

            int clampedTier = Math.Max(1, Math.Min(5, tier));
            if (alive.Buffs != null)
            {
                alive.Buffs.AddBuff("buffNemesisTier" + clampedTier);
            }

            return alive;
        }

        private static Vector3 PickDirectOffsetPosition(
            World world,
            Vector3 origin,
            float minRadius,
            float maxRadius)
        {
            double angle = Rng.NextDouble() * Math.PI * 2.0;
            double dist = minRadius + (Rng.NextDouble() * (maxRadius - minRadius));
            float x = origin.x + (float)(Math.Cos(angle) * dist);
            float z = origin.z + (float)(Math.Sin(angle) * dist);
            float y = origin.y + 0.1f;
            return new Vector3(x, y, z);
        }
    }
}