using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using RaftQoL.Core;
using RaftQoL.Ui;
using UnityEngine;

namespace RaftQoL.Features.Storage
{
    // INV-2: one key moves items from the player's inventory into every nearby chest that already holds that item.
    // On the host this runs directly and pushes vanilla close snapshots; as a guest with a modded host it sends a
    // request so the host executes atomically and broadcasts vanilla close snapshots to all peers.
    public sealed class QuickDeposit : Feature
    {
        public override string Id => "QuickDeposit";
        public override string Module => "Storage";
        public override string Name => "Quick deposit";
        public override string Description => "A key moves your items into nearby chests that already hold the same item. Works as a guest when the host also has Raft QoL.";
        public override Authority Authority => Authority.Host;
        public override bool InVanillaPlus => true;

        private const float RequestTimeout = 3f;
        private const int MaxFullItemsListed = 3;

        private ConfigEntry<KeyboardShortcut> key;
        private ConfigEntry<float> radius;
        private ConfigEntry<bool> includeHotbar;
        private ConfigEntry<bool> showToast;

        private int pendingRequestId;
        private bool pendingIncludeHotbar;
        private float pendingSentAt;

        protected override void BindSettings()
        {
            key = Bind("Key", new KeyboardShortcut(KeyCode.G), "Deposits into nearby chests.");
            radius = Bind("Range", 20f, "Chests within this distance (metres) are used.", new AcceptableValueRange<float>(5f, 100f));
            includeHotbar = Bind("Include hotbar", false, "Also deposit items from the hotbar.");
            showToast = Bind("Show summary", true, "Show how many items went into how many chests.");
        }

        protected override void OnEnable()
        {
            ModNet.Register(ModOp.QuickDepositReq, OnDepositRequest);
            ModNet.Register(ModOp.QuickDepositRes, OnDepositResponse);
        }

        protected override void OnDisable()
        {
            ModNet.Unregister(ModOp.QuickDepositReq);
            ModNet.Unregister(ModOp.QuickDepositRes);
            pendingRequestId = 0;
        }

        public override void Update()
        {
            NearbyChests.Track();
            if (pendingRequestId != 0 && Time.unscaledTime - pendingSentAt >= RequestTimeout)
                pendingRequestId = 0;
            if (!Game.Pressed(key)) return;
            if (Raft_Network.IsHost)
            {
                Deposit();
                return;
            }
            if (!ModNet.HostSupported)
            {
                Toast.Show("Quick deposit requires the host to have Raft QoL");
                return;
            }
            RequestDeposit();
        }

        public override void OnWorldUnloaded()
        {
            pendingRequestId = 0;
            NearbyChests.Forget();
        }

        internal void Deposit()
        {
            // Deposited hotbar stacks must not be refilled from the backpack (SmartInventory).
            Items.SmartInventory.Suppressed++;
            try { DepositNow(); }
            finally { Items.SmartInventory.Suppressed--; }
        }

        private void DepositNow()
        {
            var inventory = Game.LocalPlayer.Inventory;
            // Everything after the hotbar (the first hotslotCount slots, as in Hotbar.ContainsSlot), plus the hotbar if
            // asked. Equipment is not in allSlots.
            var sources = inventory.allSlots.Skip(includeHotbar.Value ? 0 : inventory.hotslotCount).ToList();
            var matched = new HashSet<int>();
            int moved = 0, chests = 0;
            foreach (var chest in NearbyChests.Around(radius.Value))
            {
                var chestInventory = chest.GetInventoryReference();
                var held = new HashSet<int>(chestInventory.allSlots.Where(s => !s.IsEmpty && Movable(s)).Select(s => s.itemInstance.UniqueIndex));
                if (held.Count == 0) continue;
                matched.UnionWith(held);
                int before = moved;
                foreach (var slot in sources)
                {
                    if (slot.IsEmpty || !Movable(slot) || !held.Contains(slot.itemInstance.UniqueIndex)) continue;
                    int amount = slot.itemInstance.Amount;
                    int left = chestInventory.AddItem(slot.itemInstance.UniqueName, amount);
                    if (amount - left <= 0) continue;
                    slot.RemoveItem(amount - left);
                    moved += amount - left;
                }
                if (moved == before) continue;
                chests++;
                NearbyChests.Push(chest);
            }
            var full = new Dictionary<int, int>();
            if (matched.Count > 0)
            {
                foreach (var slot in sources)
                {
                    if (slot.IsEmpty || !Movable(slot)) continue;
                    int id = slot.itemInstance.UniqueIndex;
                    if (!matched.Contains(id)) continue;
                    full.TryGetValue(id, out int cur);
                    full[id] = cur + slot.itemInstance.Amount;
                }
            }
            NearbyChests.InvalidateCache();
            if (moved > 0) inventory.hotbar.ReselectCurrentSlot();
            if (showToast.Value)
                Toast.Show(FormatSummary(moved, chests, full));
        }

        private void RequestDeposit()
        {
            if (pendingRequestId != 0) return;
            var inventory = Game.LocalPlayer.Inventory;
            bool withHotbar = includeHotbar.Value;
            var totals = new Dictionary<int, int>();
            foreach (var slot in inventory.allSlots.Skip(withHotbar ? 0 : inventory.hotslotCount))
            {
                if (slot.IsEmpty || !Movable(slot)) continue;
                int id = slot.itemInstance.UniqueIndex;
                totals.TryGetValue(id, out int cur);
                totals[id] = cur + slot.itemInstance.Amount;
            }
            if (totals.Count == 0)
            {
                if (showToast.Value) Toast.Show("Nothing to deposit nearby");
                return;
            }

            int reqId = ModNet.NextRequestId();
            pendingRequestId = reqId;
            pendingIncludeHotbar = withHotbar;
            pendingSentAt = Time.unscaledTime;
            ModNet.SendToHost(ModOp.QuickDepositReq, w =>
            {
                w.Write(reqId);
                w.Write(radius.Value);
                w.Write(totals.Count);
                foreach (var pair in totals)
                {
                    w.Write(pair.Key);
                    w.Write(pair.Value);
                }
            });
        }

        private void OnDepositRequest(Network_UserId sender, BinaryReader r)
        {
            if (!Raft_Network.IsHost || !Game.InWorld) return;
            int reqId = r.ReadInt32();
            float reqRadius = Mathf.Clamp(r.ReadSingle(), 5f, 100f);
            int count = r.ReadInt32();
            var offered = new List<KeyValuePair<int, int>>(count);
            for (int i = 0; i < count; i++)
                offered.Add(new KeyValuePair<int, int>(r.ReadInt32(), r.ReadInt32()));

            var accepted = new Dictionary<int, int>();
            var full = new Dictionary<int, int>();
            int moved = 0, chests = 0;
            var remote = NearbyChests.FindPlayer(sender);
            if (remote != null)
            {
                NearbyChests.SettleFor(remote);
                var remaining = new Dictionary<int, int>();
                foreach (var pair in offered)
                    if (pair.Value > 0) remaining[pair.Key] = pair.Value;

                var matched = new HashSet<int>();
                foreach (var chest in NearbyChests.Around(remote.transform.position, reqRadius))
                {
                    var chestInventory = chest.GetInventoryReference();
                    var held = new HashSet<int>(chestInventory.allSlots.Where(s => !s.IsEmpty && Movable(s)).Select(s => s.itemInstance.UniqueIndex));
                    if (held.Count == 0) continue;
                    matched.UnionWith(held);
                    int before = moved;
                    foreach (int itemIndex in held)
                    {
                        if (!remaining.TryGetValue(itemIndex, out int want) || want <= 0) continue;
                        var item = ItemManager.GetItemByIndex(itemIndex);
                        if (item == null || !MovableItem(item)) continue;
                        int stack = Mathf.Max(1, item.settings_Inventory.StackSize);
                        int deposited = 0;
                        // Add one stack at a time so AddItem never oversizes an empty chest slot.
                        while (want > 0)
                        {
                            int chunk = Mathf.Min(want, stack);
                            int left = chestInventory.AddItem(item.UniqueName, chunk);
                            int added = chunk - left;
                            if (added <= 0) break;
                            deposited += added;
                            want -= added;
                        }
                        if (deposited <= 0) continue;
                        remaining[itemIndex] = want;
                        accepted.TryGetValue(itemIndex, out int prev);
                        accepted[itemIndex] = prev + deposited;
                        moved += deposited;
                    }
                    if (moved == before) continue;
                    chests++;
                    NearbyChests.Push(chest);
                }
                foreach (var pair in remaining)
                {
                    if (pair.Value > 0 && matched.Contains(pair.Key))
                        full[pair.Key] = pair.Value;
                }
                NearbyChests.InvalidateCache();
            }

            ModNet.SendTo(sender, ModOp.QuickDepositRes, w =>
            {
                w.Write(reqId);
                w.Write(moved);
                w.Write(chests);
                w.Write(accepted.Count);
                foreach (var pair in accepted)
                {
                    w.Write(pair.Key);
                    w.Write(pair.Value);
                }
                w.Write(full.Count);
                foreach (var pair in full)
                {
                    w.Write(pair.Key);
                    w.Write(pair.Value);
                }
            });
        }

        private void OnDepositResponse(Network_UserId sender, BinaryReader r)
        {
            if (Raft_Network.IsHost || !Game.InWorld) return;
            int reqId = r.ReadInt32();
            int moved = r.ReadInt32();
            int chests = r.ReadInt32();
            int count = r.ReadInt32();
            var accepted = new Dictionary<int, int>(count);
            for (int i = 0; i < count; i++)
                accepted[r.ReadInt32()] = r.ReadInt32();
            var full = new Dictionary<int, int>();
            if (r.BaseStream.Position < r.BaseStream.Length)
            {
                int fullCount = r.ReadInt32();
                for (int i = 0; i < fullCount; i++)
                    full[r.ReadInt32()] = r.ReadInt32();
            }

            if (reqId != pendingRequestId) return;
            pendingRequestId = 0;

            var inventory = Game.LocalPlayer.Inventory;
            Items.SmartInventory.Suppressed++;
            try
            {
                var sources = inventory.allSlots.Skip(pendingIncludeHotbar ? 0 : inventory.hotslotCount);
                foreach (var slot in sources)
                {
                    if (slot.IsEmpty || !Movable(slot)) continue;
                    int id = slot.itemInstance.UniqueIndex;
                    if (!accepted.TryGetValue(id, out int take) || take <= 0) continue;
                    int remove = Mathf.Min(take, slot.itemInstance.Amount);
                    slot.RemoveItem(remove);
                    accepted[id] = take - remove;
                }
                if (moved > 0) inventory.hotbar.ReselectCurrentSlot();
            }
            finally
            {
                Items.SmartInventory.Suppressed--;
            }

            if (showToast.Value)
                Toast.Show(FormatSummary(moved, chests, full));
        }

        private static string FormatSummary(int moved, int chests, Dictionary<int, int> full)
        {
            string fullList = FormatFullList(full);
            if (moved > 0)
            {
                string chestWord = chests == 1 ? "chest" : "chests";
                if (string.IsNullOrEmpty(fullList))
                    return $"Deposited {moved} items into {chests} {chestWord}";
                return $"Deposited {moved} into {chests} {chestWord} (full: {fullList})";
            }
            if (!string.IsNullOrEmpty(fullList))
                return $"Chests full: {fullList}";
            return "Nothing to deposit nearby";
        }

        private static string FormatFullList(Dictionary<int, int> full)
        {
            if (full == null || full.Count == 0) return "";
            var named = full
                .Where(p => p.Value > 0)
                .Select(p =>
                {
                    var item = ItemManager.GetItemByIndex(p.Key);
                    string name = item != null && !string.IsNullOrEmpty(item.settings_Inventory.DisplayName)
                        ? item.settings_Inventory.DisplayName
                        : (item != null ? item.UniqueName : $"#{p.Key}");
                    return new KeyValuePair<string, int>(name, p.Value);
                })
                .OrderByDescending(p => p.Value)
                .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (named.Count == 0) return "";
            var shown = named.Take(MaxFullItemsListed).Select(p => $"{p.Key} {p.Value}").ToList();
            int extra = named.Count - shown.Count;
            if (extra > 0) shown.Add($"+{extra} more");
            return string.Join(", ", shown);
        }

        // Plain stackable resources only: never tools, weapons, equipment or anything with durability.
        private static bool Movable(Slot slot)
        {
            var item = slot.itemInstance;
            return item.settings_Inventory.Stackable && item.BaseItemMaxUses <= 1 && slot.slotType != SlotType.Equipment;
        }

        private static bool MovableItem(Item_Base item) => item.settings_Inventory.Stackable && item.MaxUses <= 1;
    }
}
