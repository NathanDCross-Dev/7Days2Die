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

            DrainContainerSlots(player.bag, "bag", record.Items);
            DrainContainerSlots(player.inventory, "belt", record.Items);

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

        private static void DrainContainerSlots(
            object container,
            string slotGroup,
            List<SerializedItemEntry> destination)
        {
            if (container == null) return;

            Type t = container.GetType();
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic;

            object raw = null;
            System.Reflection.MethodInfo getSlots = t.GetMethod("GetSlots", flags, null, Type.EmptyTypes, null);
            if (getSlots != null)
            {
                raw = getSlots.Invoke(container, null);
            }

            if (raw == null)
            {
                string[] memberNames = { "ItemGrid", "items", "slots", "m_Slots" };
                for (int m = 0; memberNames.Length > m && raw == null; m++)
                {
                    System.Reflection.PropertyInfo prop = t.GetProperty(memberNames[m], flags);
                    if (prop != null)
                    {
                        raw = prop.GetValue(container, null);
                        continue;
                    }
                    System.Reflection.FieldInfo field = t.GetField(memberNames[m], flags);
                    if (field != null)
                    {
                        raw = field.GetValue(container);
                    }
                }
            }

            if (raw is ItemStack[] stackArray)
            {
                for (int i = 0; stackArray.Length > i; i++)
                {
                    AddAndClearSlot(stackArray, i, slotGroup, destination);
                }

                System.Reflection.MethodInfo setSlots = t.GetMethod("SetSlots", flags, null, new[] { typeof(ItemStack[]) }, null);
                if (setSlots != null)
                {
                    setSlots.Invoke(container, new object[] { stackArray });
                }
                return;
            }

            if (raw is System.Collections.IList list)
            {
                for (int i = 0; list.Count > i; i++)
                {
                    object elem = list[i];
                    if (elem is ItemStack st)
                    {
                        if (st.IsEmpty() || st.itemValue == null || st.itemValue.ItemClass == null) continue;
                        string name = st.itemValue.ItemClass.GetItemName();
                        if (string.IsNullOrEmpty(name)) continue;
                        destination.Add(new SerializedItemEntry
                        {
                            ItemName = name,
                            Count = st.count,
                            Quality = st.itemValue.Quality,
                            UseTimes = st.itemValue.UseTimes,
                            Meta = (byte)st.itemValue.Meta,
                            SlotGroup = slotGroup
                        });
                        if (!list.IsFixedSize && !list.IsReadOnly)
                        {
                            list[i] = ItemStack.Empty.Clone();
                        }
                    }
                    else if (elem != null)
                    {
                        System.Reflection.FieldInfo stackField = elem.GetType().GetField("itemStack", flags);
                        if (stackField != null && stackField.GetValue(elem) is ItemStack nested)
                        {
                            if (nested.IsEmpty() || nested.itemValue == null || nested.itemValue.ItemClass == null) continue;
                            string name = nested.itemValue.ItemClass.GetItemName();
                            if (string.IsNullOrEmpty(name)) continue;
                            destination.Add(new SerializedItemEntry
                            {
                                ItemName = name,
                                Count = nested.count,
                                Quality = nested.itemValue.Quality,
                                UseTimes = nested.itemValue.UseTimes,
                                Meta = (byte)nested.itemValue.Meta,
                                SlotGroup = slotGroup
                            });
                            stackField.SetValue(elem, ItemStack.Empty.Clone());
                        }
                    }
                }
            }
        }

        public static HijackedBackpackRecord AbsorbEntityBackpack(
            EntityBackpack bagEntity,
            int ownerEntityId,
            EntityAlive zombie)
        {
            if (bagEntity == null) return null;

            var record = new HijackedBackpackRecord
            {
                StashId = Guid.NewGuid().ToString("N"),
                OwnerPlayerId = "ent_" + ownerEntityId,
                OwnerName = zombie != null ? zombie.EntityName : "Survivor",
                BoundZombieEntityId = zombie != null ? zombie.entityId : -1,
                RivalKey = string.Empty,
                RivalTier = 1,
                VariantDisplayName = zombie != null ? zombie.EntityName : "Turned Survivor",
                LastX = bagEntity.position.x,
                LastY = bagEntity.position.y,
                LastZ = bagEntity.position.z,
                CapturedUtcUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                PendingOrphanReattach = zombie == null
            };

            DrainContainerSlots(bagEntity, "bag", record.Items);
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic;
            foreach (var f in bagEntity.GetType().GetFields(flags))
            {
                string tn = f.FieldType.Name;
                if (tn.IndexOf("LootContainer", StringComparison.OrdinalIgnoreCase) >= 0
                    || tn.IndexOf("Lootable", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    DrainContainerSlots(f.GetValue(bagEntity), "bag", record.Items);
                }
            }
            if (record.Items.Count == 0) return null;
            lock (SyncRoot)
            {
                if (zombie != null)
                    ByZombieId[zombie.entityId] = record;
                else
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
                Meta = (byte)stack.itemValue.Meta,
                SlotGroup = slotGroup
            });

            slots[index] = ItemStack.Empty.Clone();
        }

                private static void SpawnStashContainer(World world, Vector3 dropPos, HijackedBackpackRecord record)
        {
            GameManager gm = GameManager.Instance;
            if (gm == null || record == null || record.Items == null) return;

            for (int i = 0; record.Items.Count > i; i++)
            {
                SerializedItemEntry entry = record.Items[i];
                ItemValue itemValue = ItemClass.GetItem(entry.ItemName, false);
                if (itemValue == null || itemValue.IsEmpty()) continue;

                if (entry.Quality > 0)
                {
                    itemValue.Quality = (ushort)entry.Quality;
                }
                itemValue.UseTimes = entry.UseTimes;
                itemValue.Meta = entry.Meta;

                ItemStack stack = new ItemStack(itemValue, Math.Max(1, entry.Count));
                gm.ItemDropServer(stack, dropPos, Vector3.zero, -1, 120f, false);
            }
        }

        private static void LoadFromDiskUnlocked()
        {
            ByZombieId.Clear();
            OrphanStashes.Clear();

            if (string.IsNullOrEmpty(_storePath) || !File.Exists(_storePath)) return;

            string[] lines = File.ReadAllLines(_storePath, Encoding.UTF8);
            HijackedBackpackRecord current = null;

            for (int i = 0; lines.Length > i; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;

                string[] parts = line.Split('\t');
                if (parts[0] == "STASH" && parts.Length >= 9)
                {
                    current = new HijackedBackpackRecord
                    {
                        StashId = parts[1],
                        OwnerPlayerId = parts[2],
                        OwnerName = parts[3],
                        BoundZombieEntityId = -1,
                        RivalKey = parts[4],
                        RivalTier = ParseInt(parts[5], 1),
                        VariantDisplayName = parts[6],
                        LastX = ParseFloat(parts[7], 0f),
                        LastY = ParseFloat(parts[8], 0f),
                        LastZ = parts.Length > 9 ? ParseFloat(parts[9], 0f) : 0f,
                        CapturedUtcUnix = parts.Length > 10 ? ParseLong(parts[10], 0L) : 0L,
                        PendingOrphanReattach = true
                    };
                    OrphanStashes.Add(current);
                }
                else if (parts[0] == "ITEM" && current != null && parts.Length >= 7)
                {
                    current.Items.Add(new SerializedItemEntry
                    {
                        ItemName = parts[1],
                        Count = ParseInt(parts[2], 1),
                        Quality = ParseInt(parts[3], 0),
                        UseTimes = ParseFloat(parts[4], 0f),
                        Meta = (byte)ParseInt(parts[5], 0),
                        SlotGroup = parts[6]
                    });
                }
            }
        }

        private static void SaveToDiskUnlocked()
        {
            if (string.IsNullOrEmpty(_storePath)) return;

            var sb = new StringBuilder();
            foreach (HijackedBackpackRecord active in ByZombieId.Values)
            {
                AppendRecordLines(sb, active);
            }

            for (int i = 0; OrphanStashes.Count > i; i++)
            {
                AppendRecordLines(sb, OrphanStashes[i]);
            }

            string tempPath = _storePath + ".tmp";
            File.WriteAllText(tempPath, sb.ToString(), Encoding.UTF8);
            if (File.Exists(_storePath))
            {
                File.Replace(tempPath, _storePath, null);
            }
            else
            {
                File.Move(tempPath, _storePath);
            }
        }

        private static void AppendRecordLines(StringBuilder sb, HijackedBackpackRecord rec)
        {
            if (rec == null || rec.Items == null || rec.Items.Count == 0) return;

            sb.Append("STASH\t")
              .Append(Clean(rec.StashId)).Append('\t')
              .Append(Clean(rec.OwnerPlayerId)).Append('\t')
              .Append(Clean(rec.OwnerName)).Append('\t')
              .Append(Clean(rec.RivalKey)).Append('\t')
              .Append(rec.RivalTier).Append('\t')
              .Append(Clean(rec.VariantDisplayName)).Append('\t')
              .Append(rec.LastX).Append('\t')
              .Append(rec.LastY).Append('\t')
              .Append(rec.LastZ).Append('\t')
              .Append(rec.CapturedUtcUnix).Append('\n');

            for (int i = 0; rec.Items.Count > i; i++)
            {
                SerializedItemEntry item = rec.Items[i];
                sb.Append("ITEM\t")
                  .Append(Clean(item.ItemName)).Append('\t')
                  .Append(item.Count).Append('\t')
                  .Append(item.Quality).Append('\t')
                  .Append(item.UseTimes).Append('\t')
                  .Append(item.Meta).Append('\t')
                  .Append(Clean(item.SlotGroup)).Append('\n');
            }
        }

        private static string Clean(string val)
        {
            return (val ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static int ParseInt(string s, int fallback)
        {
            return int.TryParse(s, out int v) ? v : fallback;
        }

        private static long ParseLong(string s, long fallback)
        {
            return long.TryParse(s, out long v) ? v : fallback;
        }

        private static float ParseFloat(string s, float fallback)
        {
            return float.TryParse(s, out float v) ? v : fallback;
        }
    }
}
