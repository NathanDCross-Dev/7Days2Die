using System;
using System.Collections.Generic;
using UnityEngine;

namespace NdcServerCore
{
    public enum TurnedTier
    {
        None = 0,
        Generic = 1,
        Advanced = 2,
        Elite = 3,
        Specialized = 4,
        Location = 5,
        Legendary = 6
    }

    public sealed class TurnedVariantSelection
    {
        public TurnedTier Tier;
        public string RuleId;
        public string EntityClassName;
        public string FallbackEntityClassName;
        public string DisplayName;
    }

    public sealed class PlayerDeathContext
    {
        public DateTimeOffset LastDamageUtc = DateTimeOffset.MinValue;
        public EnumDamageTypes LastDamageType = EnumDamageTypes.None;
        public EnumDamageSource LastDamageSource = EnumDamageSource.External;
        public string LastAttackerClass = string.Empty;
        public bool HitByMinibike;
        public bool WasMountedOnMinibike;
        public DateTimeOffset LastTreeChopUtc = DateTimeOffset.MinValue;
        public float LastKnownInfection;
        public readonly Dictionary<string, DateTimeOffset> LastSeenBuffsUtc =
            new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
    }

    public static class TurnedVariantRouter
    {
        public const float Infection25Threshold = 6300f;
        public const float Infection60Threshold = 15120f;
        public const float Infection100Threshold = 25200f;
        public const double BuffGraceSeconds = 35.0;
        public const string BiohazardInfectionBuff = "buffNdcBioInfection";
        public const string AteGlassBuff = "buffNdcAteGlass";

        private static readonly Dictionary<int, PlayerDeathContext> ContextByEntityId =
            new Dictionary<int, PlayerDeathContext>();

        private static readonly System.Random Rng = new System.Random();

        private static readonly (string EntityClass, string DisplayName)[] GenericPool =
        {
            ("ndcTurnedUnfortunateLady", "Unfortunate Lady"),
            ("ndcTurnedUnluckyLady", "Unlucky Lady"),
            ("ndcTurnedShamblingLady", "Shambling Lady"),
            ("ndcTurnedBloatedCorpse", "Bloated Corpse"),
            ("ndcTurnedUnluckyMan", "Unlucky Man"),
            ("ndcTurnedShamblingMan", "Shambling Man"),
            ("ndcTurnedUnfortunateMan", "Unfortunate Man"),
            ("ndcTurnedRottingMan", "Rotting Man"),
            ("ndcTurnedDessicatedMan", "Dessicated Man")
        };

        private static readonly string[] AlcoholBuffs =
        {
            "buffBeer",
            "buffDrunkGrandpasMoonshine",
            "buffDrunkGrandpasAwesomeSauce",
            "buffDrunkGrandpasLearningElixir"
        };

        private static readonly string[] RadiationBuffs =
        {
            "buffRadiation01",
            "buffRadiation03",
            "buffRadiationPool"
        };

        private static readonly string[] FirstAidNoPainkillerBuffs =
        {
            "buffHealHealth",
            "buffInjuryAbrasionTreated",
            "buffLegSplinted",
            "buffLegCast",
            "buffArmSplinted",
            "buffArmCast"
        };

        public static PlayerDeathContext GetOrCreateContext(int playerEntityId)
        {
            if (!ContextByEntityId.TryGetValue(playerEntityId, out var ctx))
            {
                ctx = new PlayerDeathContext();
                ContextByEntityId[playerEntityId] = ctx;
            }
            return ctx;
        }

        public static void RecordTreeChop(int playerEntityId)
        {
            var ctx = GetOrCreateContext(playerEntityId);
            ctx.LastTreeChopUtc = DateTimeOffset.UtcNow;
        }

        public static void RecordDamage(EntityPlayer player, DamageResponse dmResponse, Entity attacker)
        {
            if (player == null) return;
            var ctx = GetOrCreateContext(player.entityId);
            ctx.LastDamageUtc = DateTimeOffset.UtcNow;
            ctx.WasMountedOnMinibike = IsOnMinibike(player);

            if (dmResponse.Source != null)
            {
                ctx.LastDamageType = dmResponse.Source.GetDamageType();
                ctx.LastDamageSource = dmResponse.Source.damageSource;
                ctx.HitByMinibike = IsMinibikeEntity(attacker) ||
                                    (dmResponse.Source.ToString() ?? string.Empty)
                                        .IndexOf("minibike", StringComparison.OrdinalIgnoreCase) >= 0;
            }

            ctx.LastAttackerClass = attacker != null
                ? EntityClass.GetEntityClassName(attacker.entityClass) ?? string.Empty
                : string.Empty;
        }
        public static TurnedVariantSelection ResolveOnDeath(EntityPlayer player, World world)
        {
            if (player == null || world == null) return null;

            var ctx = GetOrCreateContext(player.entityId);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            SnapshotActiveBuffs(player, now);

            bool ateGlassRecently = HasBuff(player, AteGlassBuff);
            bool hungryRecently = HasAnyBuff(player, "buffStatusHungry02", "buffStatusHungry03");

            float infection = 0f;
            if (player.Buffs != null)
            {
                infection = Math.Max(
                    player.Buffs.GetCustomVar("infectionCounter"),
                    player.Buffs.GetCustomVar("$infectionCounter"));

                if (!(infection > 0f))
                {
                    if (player.Buffs.HasBuff("buffInfection04")) infection = Infection100Threshold;
                    else if (player.Buffs.HasBuff("buffInfection03Untreated") || player.Buffs.HasBuff("buffInfection03GetBetter")) infection = 18000f;
                    else if (player.Buffs.HasBuff("buffInfection02Untreated") || player.Buffs.HasBuff("buffInfection02GetBetter")) infection = 10000f;
                    else if (player.Buffs.HasBuff(BiohazardInfectionBuff)) infection = 10000f;
                    else if (player.Buffs.HasBuff("buffInfectionMain")
                             || player.Buffs.HasBuff("buffInfection01Untreated")
                             || player.Buffs.HasBuff("buffInfection01GetBetter")) infection = 2500f;
                }
            }

            if (ctx.LastKnownInfection > infection)
            {
                infection = ctx.LastKnownInfection;
            }
            ctx.LastKnownInfection = 0f;

            try
            {
                SdtdConsole.Instance.Output("[NDC_ServerCore] Death check for " + player.EntityName + " infection=" + infection);
                if (!(infection > 0f)) return null;

                string poi = GetCurrentPoiPrefabName(player, world);
                string biome = player.biomeStandingOn != null ? player.biomeStandingOn.m_sBiomeName ?? string.Empty : string.Empty;
                bool isBloodMoon = SkyManager.IsBloodMoonVisible();

                if (infection >= Infection100Threshold && isBloodMoon)
                {
                    if (IsWolfClass(ctx.LastAttackerClass))
                    {
                        return Pick(TurnedTier.Legendary, "legendary_lycan", "ndcLycan", "zombieFrostclaw", "Lycan");
                    }
                    if (HasAnyBuff(player, "buffElementSweltering", "buffNdcDesertHeat"))
                    {
                        return Pick(TurnedTier.Legendary, "legendary_mummy", "ndcMummy", "zombiePlagueSpitter", "Mummy");
                    }
                }

                var locPick = TryResolveLocation(player, poi, biome, ateGlassRecently, hungryRecently);
                if (locPick != null) return locPick;

                if (infection > Infection60Threshold)
                {
                    bool onFire = HasBuff(player, "buffIsOnFire");
                    if (infection >= Infection100Threshold && onFire)
                    {
                        return Pick(TurnedTier.Specialized, "spec_slendermin_2", "ndcTurnedSlenderminSecond", "zombieWightFeral", "Slendermin the Second");
                    }
                    if (infection >= Infection100Threshold)
                    {
                        return Pick(TurnedTier.Specialized, "spec_slendermin_1", "ndcTurnedSlenderminFirst", "zombieWightFeral", "Slendermin the First");
                    }
                    if (ctx.LastDamageType == EnumDamageTypes.Heat && HasBuff(player, "buffArmBroken") && HasBuff(player, "buffLegBroken"))
                    {
                        return Pick(TurnedTier.Specialized, "spec_mr_koolaid", "ndcTurnedMrKoolaid", "zombieDemolition", "Mr. Koolaid");
                    }
                    if (ateGlassRecently)
                    {
                        return Pick(TurnedTier.Specialized, "spec_sad_sally", "ndcTurnedSadSally", "zombieScreamer", "Sad Sally");
                    }
                    if (ctx.LastDamageType == EnumDamageTypes.Falling)
                    {
                        return Pick(TurnedTier.Specialized, "spec_petey_parker", "ndcTurnedPeteyParker", "zombieSpider", "Petey Parker");
                    }
                    if (ctx.WasMountedOnMinibike || IsOnMinibike(player) || ctx.HitByMinibike)
                    {
                        return Pick(TurnedTier.Specialized, "spec_gai_toni", "ndcTurnedGaiToni", "zombieBiker", "Gai Toni");
                    }
                    if (HasAnyBuff(player, "buffDrowning01", "buffDrowning02", "buffDrowning03") && IsUnderground(player, world))
                    {
                        return Pick(TurnedTier.Specialized, "spec_herobrine", "ndcTurnedHerobrine", "zombieUtilityWorker", "Herobrine");
                    }
                    if (ctx.LastDamageType == EnumDamageTypes.Crushing)
                    {
                        return Pick(TurnedTier.Specialized, "spec_union_worker", "ndcTurnedUnionWorker", "zombieUtilityWorker", "Union Worker");
                    }
                }

                if (infection > Infection25Threshold)
                {
                    bool hasRad = HasAnyBuff(player, RadiationBuffs);

                    if (HasBuff(player, BiohazardInfectionBuff))
                    {
                        return Pick(TurnedTier.Elite, "elite_cdc_agent", "ndcTurnedCdcAgent", "zombieMaleHazmat", "CDC Agent");
                    }
                    if (hasRad && HasBuff(player, "buffDrugPainkillers"))
                    {
                        return Pick(TurnedTier.Elite, "elite_jesse_white", "ndcTurnedJesseWhite", "zombieMaleHazmat", "Jesse White");
                    }
                    if (hasRad && HasBuff(player, "buffDrugSteroids"))
                    {
                        return Pick(TurnedTier.Elite, "elite_walter_pinkerton", "ndcTurnedWalterPinkerton", "zombieMaleHazmat", "Walter Pinkerton");
                    }
                    if (HasAnyBuff(player, AlcoholBuffs))
                    {
                        return Pick(TurnedTier.Elite, "elite_drunk_daisy", "ndcTurnedDrunkDaisy", "zombiePartyGirl", "Drunk Daisy");
                    }
                    if (5.0 >= (now - ctx.LastTreeChopUtc).TotalSeconds)
                    {
                        return Pick(TurnedTier.Elite, "elite_paul_bunyan", "ndcTurnedPaulBunyan", "zombieLumberjack", "Paul Bunyan");
                    }
                    if (HasBuff(player, "buffIsOnFire"))
                    {
                        return Pick(TurnedTier.Advanced, "adv_mr_jerky", "ndcTurnedMrJerky", "zombieBurnt", "Mr. Jerky");
                    }
                    if (HasBuff(player, "buffLegBroken"))
                    {
                        return Pick(TurnedTier.Advanced, "adv_joe_swanson", "ndcTurnedJoeSwanson", "zombieSteveCrawler", "Joe Swanson");
                    }
                    if (HasAnyBuff(player, "buffElementHot", "buffElementSweltering", "buffNdcDesertHeat"))
                    {
                        return Pick(TurnedTier.Advanced, "adv_dehydrated_dave", "ndcTurnedDehydratedDave", "zombieRancher", "Dehydrated Dave");
                    }
                    if (hasRad)
                    {
                        return Pick(TurnedTier.Advanced, "adv_nuclear_worker", "ndcTurnedNuclearWorker", "zombieMaleHazmat", "Nuclear Plant Worker");
                    }
                    if (hungryRecently)
                    {
                        return Pick(TurnedTier.Advanced, "adv_fat_phil", "ndcTurnedFatPhil", "zombieFatHawaiian", "Fat Phil");
                    }
                    if (HasAnyBuff(player, "buffStatusThirsty02", "buffStatusThirsty03"))
                    {
                        return Pick(TurnedTier.Advanced, "adv_thirsty_bertha", "ndcTurnedThirstyBertha", "zombieFemaleFat", "Thirsty Bertha");
                    }
                }

                var generic = GenericPool[Rng.Next(GenericPool.Length)];
                return Pick(TurnedTier.Generic, "generic_" + generic.EntityClass, generic.EntityClass, "zombieBoe", generic.DisplayName);
            }
            finally
            {
                ctx.LastSeenBuffsUtc.Clear();
            }
        }
        private static TurnedVariantSelection TryResolveLocation(EntityPlayer player, string poi, string biome, bool ateGlassRecently, bool hungryRecently)
        {
            if (IsHospitalPoi(poi))
            {
                if (HasBuff(player, "buffDrugPainkillers"))
                {
                    return Pick(TurnedTier.Location, "loc_jackie", "ndcTurnedJackie", "zombieNurse", "Jackie");
                }
                if (HasAnyBuff(player, FirstAidNoPainkillerBuffs))
                {
                    return Pick(TurnedTier.Location, "loc_meredith", "ndcTurnedMeredith", "zombieNurse", "Meredith");
                }
            }

            if (IsOfficePoi(poi))
            {
                if (ateGlassRecently)
                {
                    return Pick(TurnedTier.Location, "loc_fired_accountant", "ndcTurnedFiredAccountant", "zombieBusinessMan", "Fired Accountant");
                }
                return Pick(TurnedTier.Location, "loc_stockbroker", "ndcTurnedStockbroker", "zombieBusinessMan", "Stockbroker");
            }

            if (poi.StartsWith("bowling_alley_", StringComparison.OrdinalIgnoreCase))
            {
                if (HasAnyBuff(player, "buffArmSprained", "buffArmBroken"))
                {
                    return Pick(TurnedTier.Location, "loc_dude_lebowski", "ndcTurnedDudeLebowski", "zombieBowler", "Dude Lebowski");
                }
                return Pick(TurnedTier.Location, "loc_amateur_bowler", "ndcTurnedAmateurBowler", "zombieBowler", "Amateur League Bowler");
            }

            bool isJailOrPrison = poi.StartsWith("prison_", StringComparison.OrdinalIgnoreCase)
                                  || poi.Equals("oldwest_jail", StringComparison.OrdinalIgnoreCase);
            bool isPolice = poi.StartsWith("police_station_", StringComparison.OrdinalIgnoreCase)
                            || poi.StartsWith("countrytown_police_", StringComparison.OrdinalIgnoreCase);

            if ((isJailOrPrison || isPolice) && hungryRecently)
            {
                return Pick(TurnedTier.Location, "loc_paul_blart", "ndcTurnedPaulBlart", "zombieFatCop", "Paul Blart");
            }

            if (isJailOrPrison)
            {
                if (HasAnyBuff(player, "buffInjuryBleeding", "buffInjuryBleedingOne", "buffInjuryBleedingTwo", "buffLaceration", "buffInternalBleeding"))
                {
                    return Pick(TurnedTier.Location, "loc_billy_snitch", "ndcTurnedBillySnitch", "zombieInmate", "Billy the Snitch");
                }
                return Pick(TurnedTier.Location, "loc_conman_carl", "ndcTurnedConmanCarl", "zombieInmate", "Conman Carl");
            }

            if (poi.StartsWith("school_", StringComparison.OrdinalIgnoreCase)
                || poi.StartsWith("remnant_school_", StringComparison.OrdinalIgnoreCase))
            {
                if (HasAnyBuff(player, "buffInjuryConcussion", "buffArmSprained", "buffArmBroken", "buffLegSprained", "buffLegBroken"))
                {
                    return Pick(TurnedTier.Location, "loc_ryan_duhn", "ndcTurnedRyanDuhn", "zombieSkateboarder", "Ryan Duhn");
                }
                if (HasBuff(player, "buffElementWet"))
                {
                    return Pick(TurnedTier.Location, "loc_yan_itor", "ndcTurnedYanItor", "zombieJanitor", "Yan Itor");
                }
            }

            if (poi.StartsWith("army_camp_", StringComparison.OrdinalIgnoreCase)
                || poi.StartsWith("base_military_", StringComparison.OrdinalIgnoreCase)
                || poi.Equals("installation_red_mesa", StringComparison.OrdinalIgnoreCase))
            {
                return Pick(TurnedTier.Location, "loc_gi_zed", "ndcTurnedGiZed", "zombieSoldier", "GI Zed");
            }

            if (poi.StartsWith("farm_", StringComparison.OrdinalIgnoreCase)
                || poi.StartsWith("remnant_farm_", StringComparison.OrdinalIgnoreCase)
                || poi.StartsWith("barn_", StringComparison.OrdinalIgnoreCase))
            {
                return Pick(TurnedTier.Location, "loc_bob_bumpkin", "ndcTurnedBobBumpkin", "zombieRancher", "Bob the Bumpkin");
            }

            if (IsPharmacyPoi(poi))
            {
                return Pick(TurnedTier.Location, "loc_infected_pharmacist", "ndcTurnedInfectedPharmacist", "zombieLab", "Infected Pharmacist");
            }

            if (IsElectricStationPoi(poi) && HasBuff(player, "buffShocked"))
            {
                return Pick(TurnedTier.Location, "loc_lineworker", "ndcTurnedLineworker", "zombieUtilityWorker", "Lineworker");
            }

            if (poi.StartsWith("trader_", StringComparison.OrdinalIgnoreCase))
            {
                return Pick(TurnedTier.Location, "loc_frugal_investor", "ndcTurnedFrugalInvestor", "zombieBusinessMan", "Frugal Investor");
            }

            if (biome.Equals("snow", StringComparison.OrdinalIgnoreCase)
                && HasAnyBuff(player, "buffElementCold", "buffElementFreezing"))
            {
                return Pick(TurnedTier.Location, "loc_frozen_fred", "ndcTurnedFrozenFred", "zombieChuck", "Frozen Fred");
            }

            return null;
        }
        private static TurnedVariantSelection Pick(
            TurnedTier tier,
            string ruleId,
            string primaryClass,
            string fallbackClass,
            string displayName)
        {
            string resolved = EntityClass.list.ContainsKey(EntityClass.FromString(primaryClass))
                ? primaryClass
                : fallbackClass;

            return new TurnedVariantSelection
            {
                Tier = tier,
                RuleId = ruleId,
                EntityClassName = resolved,
                FallbackEntityClassName = fallbackClass,
                DisplayName = displayName
            };
        }

        public static void SnapshotActiveBuffs(EntityPlayer player, DateTimeOffset now)
        {
            if (player == null || player.Buffs == null) return;
            var ctx = GetOrCreateContext(player.entityId);
            var active = player.Buffs.ActiveBuffs;
            if (active == null) return;

            for (int i = 0; active.Count > i; i++)
            {
                var bv = active[i];
                if (bv != null && !string.IsNullOrEmpty(bv.BuffName))
                {
                    ctx.LastSeenBuffsUtc[bv.BuffName] = now;
                }
            }
        }

        private static bool HasBuff(EntityPlayer player, string buffName)
        {
            if (player == null || string.IsNullOrEmpty(buffName)) return false;
            if (player.Buffs != null && player.Buffs.HasBuff(buffName)) return true;

            var ctx = GetOrCreateContext(player.entityId);
            return ctx.LastSeenBuffsUtc.TryGetValue(buffName, out DateTimeOffset seenAt)
                   && BuffGraceSeconds >= (DateTimeOffset.UtcNow - seenAt).TotalSeconds;
        }

        private static bool HasAnyBuff(EntityPlayer player, params string[] buffNames)
        {
            if (player == null || buffNames == null) return false;
            for (int i = 0; buffNames.Length > i; i++)
            {
                if (HasBuff(player, buffNames[i])) return true;
            }
            return false;
        }

        private static bool IsWolfClass(string className)
        {
            return className.Equals("animalWolf", StringComparison.OrdinalIgnoreCase)
                   || className.Equals("animalDireWolf", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsMinibikeEntity(Entity entity)
        {
            if (entity == null) return false;
            string name = EntityClass.GetEntityClassName(entity.entityClass) ?? string.Empty;
            return name.IndexOf("minibike", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsOnMinibike(EntityPlayer player)
        {
            return player.AttachedToEntity != null && IsMinibikeEntity(player.AttachedToEntity);
        }

        private static bool IsUnderground(EntityPlayer player, World world)
        {
            int x = Mathf.FloorToInt(player.position.x);
            int z = Mathf.FloorToInt(player.position.z);
            int surfaceY = world.GetTerrainHeight(x, z);
            return surfaceY >= player.position.y + 2f;
        }

        private static string GetCurrentPoiPrefabName(EntityPlayer player, World world)
        {
            var prefab = world.GetPOIAtPosition(player.position, null);
            return prefab != null && prefab.prefab != null
                ? prefab.prefab.PrefabName ?? string.Empty
                : string.Empty;
        }

        private static bool IsHospitalPoi(string poi)
        {
            return poi.StartsWith("hospital_", StringComparison.OrdinalIgnoreCase)
                   || poi.StartsWith("remnant_hospital_", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("parking_lot_02", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOfficePoi(string poi)
        {
            return poi.StartsWith("office_", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("downtown_building_04", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("remnant_downtown_filler_08", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("remnant_downtown_filler_10", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("remnant_downtown_filler_16", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("remnant_downtown_filler_29", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("remnant_waste_19", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("rubble_downtown_filler_15", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPharmacyPoi(string poi)
        {
            return poi.StartsWith("store_pharmacy_", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("remnant_downtown_filler_12", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("skyscraper_03", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsElectricStationPoi(string poi)
        {
            return poi.StartsWith("utility_electric_co_", StringComparison.OrdinalIgnoreCase)
                   || poi.StartsWith("utility_substation_", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("site_utility_01", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("site_utility_02", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("site_utility_09", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("lot_countryres_13", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("lot_countryres_20", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("lot_industrial_11", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("lot_industrial_15", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("lot_industrial_16", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("remnant_waste_05", StringComparison.OrdinalIgnoreCase)
                   || poi.Equals("remnant_waste_16", StringComparison.OrdinalIgnoreCase);
        }
    }
}