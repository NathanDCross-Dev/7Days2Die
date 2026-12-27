using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace NdcServerCore
{
    [Serializable]
    public sealed class SerializedItemEntry
    {
        public string ItemName = string.Empty;
        public int Count;
        public int Quality;
        public float UseTimes;
        public byte Meta;
        public string SlotGroup = "bag";
    }

    [Serializable]
    public sealed class HijackedBackpackRecord
    {
        public string StashId = string.Empty;
        public string OwnerPlayerId = string.Empty;
        public string OwnerName = string.Empty;
        public int BoundZombieEntityId = -1;
        public string RivalKey = string.Empty;
        public int RivalTier = 1;
        public string VariantDisplayName = string.Empty;
        public float LastX;
        public float LastY;
        public float LastZ;
        public long CapturedUtcUnix;
        public bool PendingOrphanReattach;
        public List<SerializedItemEntry> Items = new List<SerializedItemEntry>();
    }

    [Serializable]
    public sealed class RivalStoreFile
    {
        public int SchemaVersion = 1;
        public List<HijackedBackpackRecord> Stashes = new List<HijackedBackpackRecord>();
    }

    public static class TurnedBackpackHijack
    {
        private static readonly object SyncRoot = new object();
        private static readonly Dictionary<int, HijackedBackpackRecord> ByZombieId =
            new Dictionary<int, HijackedBackpackRecord>();
        private static readonly List<HijackedBackpackRecord> OrphanStashes =
            new List<HijackedBackpackRecord>();

        private static string _storePath = string.Empty;

        public static void Initialize(string modDataFolder)
        {
            lock (SyncRoot)
            {
                if (!Directory.Exists(modDataFolder))
                {
                    Directory.CreateDirectory(modDataFolder);
                }

                _storePath = Path.Combine(modDataFolder, "ndc_rivals.json");
                LoadFromDiskUnlocked();
            }
        }

        public static HijackedBackpackRecord CaptureAndClearPlayerInventory(
            EntityPlayer player,
            string ownerPlayerId,
            string rivalKey,
            int rivalTier,
            string variantDisplayName)
        {
            if (player == null) return null;

            var record = new HijackedBackpackRecord
            {
                StashId = Guid.NewGuid().ToString("N"),
                OwnerPlayerId = ownerPlayerId ?? string.Empty,
                OwnerName = player.EntityName ?? "Survivor",
                BoundZombieEntityId = -1,
                RivalKey = rivalKey ?? string.Empty,
                RivalTier = Math.Max(1, Math.Min(5, rivalTier)),
                VariantDisplayName = variantDisplayName ?? "Turned Survivor",
                LastX = player.position.x,
                LastY = player.position.y,
                LastZ = player.position.z,
                CapturedUtcUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                PendingOrphanReattach = true
            };

            if (player.bag != null)
            {
                ItemStack[] bagSlots = player.bag.GetSlots();
                if (bagSlots != null)
                {
                    for (int i = 0; bagSlots.Length > i; i++)
                    {
                        AddAndClearSlot(bagSlots, i, "bag", record.Items);
                    }
                    player.bag.SetSlots(bagSlots);
                }
            }

            if (player.inventory != null)
            {
                ItemStack[] beltSlots = player.inventory.GetSlots();
                if (beltSlots != null)
                {
                    for (int i = 0; beltSlots.Length > i; i++)
                    {
                        AddAndClearSlot(beltSlots, i, "belt", record.Items);
                    }
                    player.inventory.SetSlots(beltSlots);
                }
            }

            if (record.Items.Count == 0)
            {
                return null;
            }

            lock (SyncRoot)
            {
                OrphanStashes.Add(record);
                SaveToDiskUnlocked();
            }

            return record;
        }

        public static void BindToSpawnedZombie(HijackedBackpackRecord record, EntityAlive zombie)
        {
            if (record == null || zombie == null) return;

            lock (SyncRoot)
            {
                OrphanStashes.Remove(record);
                record.BoundZombieEntityId = zombie.entityId;
                record.PendingOrphanReattach = false;
                record.LastX = zombie.position.x;
                record.LastY = zombie.position.y;
                record.LastZ = zombie.position.z;
                ByZombieId[zombie.entityId] = record;
                SaveToDiskUnlocked();
            }
        }
        public static bool TryTakeOrphanForRival(string rivalKey, out HijackedBackpackRecord record)
        {
            record = null;
            if (string.IsNullOrEmpty(rivalKey)) return false;

            lock (SyncRoot)
            {
                for (int i = 0; OrphanStashes.Count > i; i++)
                {
                    if (OrphanStashes[i].RivalKey.Equals(rivalKey, StringComparison.OrdinalIgnoreCase))
                    {
                        record = OrphanStashes[i];
                        return true;
                    }
                }
            }

            return false;
        }

        public static void MarkZombieUnloadedOrDespawned(int zombieEntityId, Vector3 lastKnownPos)
        {
            lock (SyncRoot)
            {
                if (!ByZombieId.TryGetValue(zombieEntityId, out var record)) return;

                ByZombieId.Remove(zombieEntityId);
                record.BoundZombieEntityId = -1;
                record.PendingOrphanReattach = true;
                record.LastX = lastKnownPos.x;
                record.LastY = lastKnownPos.y;
                record.LastZ = lastKnownPos.z;
                OrphanStashes.Add(record);
                SaveToDiskUnlocked();
            }
        }

        public static bool DropStashOnZombieDeath(EntityAlive zombie, World world)
        {
            if (zombie == null || world == null) return false;

            HijackedBackpackRecord record;
            lock (SyncRoot)
            {
                if (!ByZombieId.TryGetValue(zombie.entityId, out record)) return false;
                ByZombieId.Remove(zombie.entityId);
                SaveToDiskUnlocked();
            }

            Vector3 dropPos = new Vector3(zombie.position.x, zombie.position.y + 0.35f, zombie.position.z);
            SpawnStashContainer(world, dropPos, record);
            return true;
        }

        public static int DropExpiredOrphans(World world, long maxOrphanAgeSeconds)
        {
            if (world == null) return 0;

            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var expired = new List<HijackedBackpackRecord>();

            lock (SyncRoot)
            {
                for (int i = OrphanStashes.Count - 1; i >= 0; i--)
                {
                    HijackedBackpackRecord candidate = OrphanStashes[i];
                    if (nowUnix - candidate.CapturedUtcUnix >= maxOrphanAgeSeconds)
                    {
                        expired.Add(candidate);
                        OrphanStashes.RemoveAt(i);
                    }
                }

                if (expired.Count > 0)
                {
                    SaveToDiskUnlocked();
                }
            }

            for (int i = 0; expired.Count > i; i++)
            {
                HijackedBackpackRecord rec = expired[i];
                Vector3 pos = new Vector3(rec.LastX, rec.LastY + 0.35f, rec.LastZ);
                SpawnStashContainer(world, pos, rec);
            }

            return expired.Count;
        }

        private static void AddAndClearSlot(
            ItemStack[] slots,
            int index,
            string slotGroup,
            List<SerializedItemEntry> destination)
        {
            ItemStack stack = slots[index];
            if (stack == null || stack.IsEmpty() || stack.itemValue == null) return;

            ItemClass itemClass = stack.itemValue.ItemClass;
            if (itemClass == null) return;

            string itemName = itemClass.GetItemName();
            if (string.IsNullOrEmpty(itemName)) return;

            destination.Add(new SerializedItemEntry
            {
                ItemName = itemName,
                Count = stack.count,
                Quality = stack.itemValue.Quality,
                UseTimes = stack.itemValue.UseTimes,
                Meta = stack.itemValue.Meta,
                SlotGroup = slotGroup
            });

            slots[index] = ItemStack.Empty.Clone();
        }

        private static void SpawnStashContainer(World world, Vector3 dropPos, HijackedBackpackRecord record)
        {
            int containerClass = EntityClass.FromString("DroppedLootContainer");
            Entity spawned = EntityFactory.CreateEntity(containerClass, dropPos);
            EntityLootContainer bagEntity = spawned as EntityLootContainer;
            if (bagEntity == null) return;

            if (bagEntity.lootContainer != null)
            {
                for (int i = 0; record.Items.Count > i; i++)
                {
                    SerializedItemEntry entry = record.Items[i];
                    ItemValue itemValue = ItemClass.GetItem(entry.ItemName, false);
                    if (itemValue == null || itemValue.IsEmpty()) continue;

                    if (entry.Quality > 0)
                    {
                        itemValue.Quality = entry.Quality;
                    }
                    itemValue.UseTimes = entry.UseTimes;
                    itemValue.Meta = entry.Meta;

                    ItemStack stack = new ItemStack(itemValue, Math.Max(1, entry.Count));
                    if (!bagEntity.lootContainer.AddItem(stack))
                    {
                        world.GetGameManager().ItemDropServer(stack, dropPos, Vector3.zero, -1, 120f, false);
                    }
                }

                bagEntity.lootContainer.SetModified();
            }

            world.SpawnEntityInWorld(bagEntity);
        }

        private static void LoadFromDiskUnlocked()
        {
            ByZombieId.Clear();
            OrphanStashes.Clear();

            if (string.IsNullOrEmpty(_storePath) || !File.Exists(_storePath)) return;

            string json = File.ReadAllText(_storePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json)) return;

            RivalStoreFile loaded = JsonUtility.FromJson<RivalStoreFile>(json);
            if (loaded == null || loaded.Stashes == null) return;

            for (int i = 0; loaded.Stashes.Count > i; i++)
            {
                HijackedBackpackRecord rec = loaded.Stashes[i];
                if (rec == null || rec.Items == null || rec.Items.Count == 0) continue;

                rec.BoundZombieEntityId = -1;
                rec.PendingOrphanReattach = true;
                OrphanStashes.Add(rec);
            }
        }

        private static void SaveToDiskUnlocked()
        {
            if (string.IsNullOrEmpty(_storePath)) return;

            var store = new RivalStoreFile
            {
                SchemaVersion = 1,
                Stashes = new List<HijackedBackpackRecord>()
            };

            foreach (HijackedBackpackRecord active in ByZombieId.Values)
            {
                store.Stashes.Add(active);
            }

            for (int i = 0; OrphanStashes.Count > i; i++)
            {
                store.Stashes.Add(OrphanStashes[i]);
            }

            string json = JsonUtility.ToJson(store, true);
            string tempPath = _storePath + ".tmp";
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            if (File.Exists(_storePath))
            {
                File.Replace(tempPath, _storePath, null);
            }
            else
            {
                File.Move(tempPath, _storePath);
            }
        }
    }
}