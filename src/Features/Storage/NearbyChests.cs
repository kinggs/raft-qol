using System.Collections.Generic;
using System.IO;
using RaftQoL.Core;
using Steamworks;
using UnityEngine;

namespace RaftQoL.Features.Storage
{
    // Chests the local player may draw from or deposit into, and the vanilla way to sync a changed chest.
    internal static class NearbyChests
    {
        private static readonly List<Storage_Small> cache = new List<Storage_Small>();
        private static int cachedFrame = -1;
        private static float cachedRadius;

        // A client that walks away from an open chest sends a Close every frame until the host's echo arrives, and the
        // host applies each one (StorageManager.cs:73-84, :190). A chest changed between two of those would get the
        // client's old contents back, so a chest that closed in the last few seconds is left alone.
        private const float SettleSeconds = 3f;
        private static readonly Dictionary<Storage_Small, Network_Player> wasOpen = new Dictionary<Storage_Small, Network_Player>();
        private static readonly Dictionary<Storage_Small, float> closedAt = new Dictionary<Storage_Small, float>();
        private static readonly Dictionary<Storage_Small, Network_Player> closedBy = new Dictionary<Storage_Small, Network_Player>();
        private static readonly List<Storage_Small> expired = new List<Storage_Small>();
        private static int trackedFrame = -1;

        // Coalesces repeated pushes within one operation (such as BulkCraft) into one close snapshot per chest.
        private static int batchDepth;
        private static readonly HashSet<Storage_Small> pendingPushes = new HashSet<Storage_Small>();

        // Call every frame while a feature that uses chests is enabled; runs once per frame across all callers.
        public static void Track()
        {
            if (!Game.InWorld || trackedFrame == Time.frameCount) return;
            trackedFrame = Time.frameCount;
            float now = Time.unscaledTime;
            foreach (var chest in StorageManager.allStorages)
            {
                if (chest == null) continue;
                // Only a remote opener (or an unknown one: late-join Open(null)) can send duplicate Closes.
                if (chest.IsOpen && (chest.currentPlayer == null || !chest.currentPlayer.IsLocalPlayer))
                {
                    wasOpen[chest] = chest.currentPlayer;
                }
                else if (!chest.IsOpen && wasOpen.TryGetValue(chest, out var opener))
                {
                    wasOpen.Remove(chest);
                    closedAt[chest] = now;
                    if (opener != null) closedBy[chest] = opener;
                    else closedBy.Remove(chest);
                }
            }
            if (closedAt.Count > 0)
            {
                expired.Clear();
                foreach (var pair in closedAt)
                    if (pair.Key == null || now - pair.Value >= SettleSeconds) expired.Add(pair.Key);
                foreach (var chest in expired)
                {
                    closedAt.Remove(chest);
                    closedBy.Remove(chest);
                }
            }
        }

        // A reliable ordered ModNet request from the player who closed a chest proves all of their earlier Close
        // packets have already arrived on the host, so those chests no longer need the 3 s settle window.
        public static void SettleFor(Network_Player requester)
        {
            if (requester == null) return;
            expired.Clear();
            foreach (var pair in wasOpen)
                if (pair.Key == null || (!pair.Key.IsOpen && pair.Value == requester)) expired.Add(pair.Key);
            foreach (var chest in expired) wasOpen.Remove(chest);
            bool cleared = expired.Count > 0;

            expired.Clear();
            foreach (var pair in closedBy)
                if (pair.Key == null || pair.Value == requester) expired.Add(pair.Key);
            foreach (var chest in expired)
            {
                closedBy.Remove(chest);
                closedAt.Remove(chest);
            }
            if (cleared || expired.Count > 0) InvalidateCache();
        }

        public static void Forget()
        {
            wasOpen.Clear();
            closedAt.Clear();
            closedBy.Clear();
            expired.Clear();
            pendingPushes.Clear();
            batchDepth = 0;
            cachedFrame = -1;
            trackedFrame = -1;
        }

        public static void BeginBatch() => batchDepth++;

        public static void EndBatch()
        {
            if (batchDepth <= 0) return;
            batchDepth--;
            if (batchDepth > 0 || pendingPushes.Count == 0) return;
            foreach (var chest in pendingPushes)
                if (chest != null) Push(chest);
            pendingPushes.Clear();
        }

        // Defers the network snapshot until EndBatch when batching (e.g. BulkCraft), otherwise pushes immediately.
        public static void MarkDirty(Storage_Small chest)
        {
            if (chest == null) return;
            if (batchDepth > 0)
            {
                chest.UpdateStorageFillRenderers();
                pendingPushes.Add(chest);
                return;
            }
            Push(chest);
        }

        private static bool Settling(Storage_Small chest) =>
            closedAt.TryGetValue(chest, out float t) && Time.unscaledTime - t < SettleSeconds;

        // Closed, settled, non-trash storages within the radius of the local player, nearest first. Cached per frame.
        // An open chest is skipped: its opener's copy is the live one and ours is stale.
        public static List<Storage_Small> Around(float radius)
        {
            if (cachedFrame == Time.frameCount && cachedRadius == radius) return cache;
            cachedFrame = Time.frameCount;
            cachedRadius = radius;
            cache.Clear();
            var player = Game.LocalPlayer;
            if (player == null) return cache;
            CollectAround(player.transform.position, radius, cache);
            return cache;
        }

        // Closed, settled, non-trash storages within the radius of an arbitrary world position (e.g. a remote client).
        public static List<Storage_Small> Around(Vector3 origin, float radius)
        {
            var result = new List<Storage_Small>();
            CollectAround(origin, radius, result);
            return result;
        }

        private static void CollectAround(Vector3 origin, float radius, List<Storage_Small> target)
        {
            float maxSqr = radius * radius;
            foreach (var chest in StorageManager.allStorages)
            {
                if (chest == null || chest.IsOpen || Settling(chest)) continue;
                var inventory = chest.GetInventoryReference();
                if (inventory == null || inventory is Inventory_Trashcan) continue;
                if ((chest.transform.position - origin).sqrMagnitude > maxSqr) continue;
                target.Add(chest);
            }
            target.Sort((a, b) => (a.transform.position - origin).sqrMagnitude.CompareTo((b.transform.position - origin).sqrMagnitude));
        }

        // Resolves a connected peer's player object on the host.
        public static Network_Player FindPlayer(Network_UserId id)
        {
            var network = ComponentManager<Raft_Network>.Value;
            if (network == null) return null;
            return network.GetPlayerFromID(id);
        }

        // True when the inventory (including any open chest) and the nearby chests together cover every cost.
        public static bool Covers(Inventory inventory, CostMultiple[] costs, float radius)
        {
            var chests = Around(radius);
            foreach (var cost in costs)
            {
                int have = 0;
                foreach (var item in cost.items)
                {
                    if (item == null) continue;
                    have += inventory.GetItemCount(item.UniqueName) + Count(chests, item);
                    if (inventory.secondInventory != null) have += inventory.secondInventory.GetItemCount(item.UniqueName);
                }
                if (have < cost.amount) return false;
            }
            return true;
        }

        // True when the given closed chests alone cover every cost (accounting for repeated items across entries).
        public static bool CoversChests(List<Storage_Small> chests, CostMultiple[] costs)
        {
            var available = new Dictionary<int, int>();
            foreach (var cost in costs)
            {
                if (cost.amount <= 0) continue;
                int needed = cost.amount;
                foreach (var item in cost.items)
                {
                    if (item == null) continue;
                    if (!available.TryGetValue(item.UniqueIndex, out int have))
                        available[item.UniqueIndex] = have = Count(chests, item);
                    int take = Mathf.Min(have, needed);
                    available[item.UniqueIndex] = have - take;
                    needed -= take;
                    if (needed <= 0) break;
                }
                if (needed > 0) return false;
            }
            return true;
        }

        // Takes what is still owed (amounts are reduced in place) from the chests, nearest first, and pushes every chest
        // that changed.
        public static void Drain(CostMultiple[] remaining, float radius)
        {
            DrainFrom(Around(radius), remaining, push: true);
            InvalidateCache();
        }

        // Optimistic client-side deduction on local chest copies (no network push; host's close snapshot reconciles).
        public static void DrainLocalOnly(CostMultiple[] remaining, float radius)
        {
            DrainFrom(Around(radius), remaining, push: false);
            InvalidateCache();
        }

        // Host-authoritative drain around a remote player's position; pushes each changed chest via vanilla snapshots.
        public static void DrainAt(Vector3 origin, float radius, CostMultiple[] remaining)
        {
            BeginBatch();
            try { DrainFrom(Around(origin, radius), remaining, push: true); }
            finally { EndBatch(); }
            InvalidateCache();
        }

        private static void DrainFrom(List<Storage_Small> chests, CostMultiple[] remaining, bool push)
        {
            foreach (var chest in chests)
            {
                if (System.Array.TrueForAll(remaining, c => c.amount <= 0)) break;
                var inventory = chest.GetInventoryReference();
                var owed = System.Array.FindAll(remaining, c => c.amount > 0 && System.Array.Exists(c.items, i => i != null && inventory.GetItemCount(i.UniqueName) > 0));
                if (owed.Length == 0) continue;
                inventory.RemoveCostMultiple(owed, manipulateCostAmount: true);
                if (push) MarkDirty(chest);
            }
        }

        public static void WriteCosts(BinaryWriter w, CostMultiple[] costs)
        {
            int count = 0;
            foreach (var c in costs)
                if (c != null && c.amount > 0) count++;
            w.Write(count);
            foreach (var c in costs)
            {
                if (c == null || c.amount <= 0) continue;
                w.Write(c.amount);
                int items = 0;
                foreach (var item in c.items)
                    if (item != null) items++;
                w.Write(items);
                foreach (var item in c.items)
                    if (item != null) w.Write(item.UniqueIndex);
            }
        }

        public static CostMultiple[] ReadCosts(BinaryReader r)
        {
            int count = r.ReadInt32();
            var result = new CostMultiple[count];
            for (int i = 0; i < count; i++)
            {
                int amount = r.ReadInt32();
                int items = r.ReadInt32();
                var list = new List<Item_Base>(items);
                for (int j = 0; j < items; j++)
                {
                    var item = ItemManager.GetItemByIndex(r.ReadInt32());
                    if (item != null) list.Add(item);
                }
                result[i] = new CostMultiple(list.ToArray(), amount);
            }
            return result;
        }

        public static CostMultiple[] Copy(CostMultiple[] costs) => System.Array.ConvertAll(costs, c => new CostMultiple(c.items, c.amount));

        public static int Count(List<Storage_Small> chests, Item_Base item)
        {
            int total = 0;
            foreach (var chest in chests)
                total += chest.GetInventoryReference().GetItemCount(item.UniqueName);
            return total;
        }

        // Host only: a closed chest's host copy is authoritative, so after changing it locally the host pushes the
        // vanilla close snapshot. Clients apply it (SetSlotsFromRGD) and their CloseStorage returns false (not open).
        public static void Push(Storage_Small chest)
        {
            if (chest == null) return;
            chest.UpdateStorageFillRenderers();
            var player = Game.LocalPlayer;
            if (player == null || !Raft_Network.IsHost) return;
            var message = new Message_Storage_Close(Messages.StorageManager_Close, player.StorageManager, chest);
            player.Network.RPC(message, Target.Other, EP2PSend.k_EP2PSendReliable, NetworkChannel.Channel_Game);
        }

        public static void InvalidateCache() => cachedFrame = -1;
    }
}
