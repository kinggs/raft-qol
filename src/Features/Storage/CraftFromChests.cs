using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;
using FMODUnity;
using HarmonyLib;
using RaftQoL.Core;
using RaftQoL.Ui;
using UnityEngine;

namespace RaftQoL.Features.Storage
{
    // INV-1 (crafting): the crafting menu counts and uses items in closed chests near the player, after the
    // inventory and any open chest. On the host this runs directly and pushes vanilla close snapshots; as a guest with
    // a modded host, crafts that need chest materials send an atomic drain request to the host.
    public sealed class CraftFromChests : Feature
    {
        public override string Id => "CraftFromChests";
        public override string Module => "Storage";
        public override string Name => "Craft from nearby chests";
        public override string Description => "Crafting uses items from closed chests within range, after your inventory. Works as a guest when the host also has Raft QoL.";
        public override Authority Authority => Authority.Host;
        public override bool InVanillaPlus => true;

        private const float RequestTimeout = 3f;

        private sealed class PendingCraft
        {
            public int RequestId;
            public CraftingMenu Menu;
            public Item_Base Item;
            public int Crafts;
            public CostMultiple[] LocalCosts;
            public bool PlaySound;
            public float SentAt;
        }

        private static ConfigEntry<float> radius;
        private static PendingCraft pendingCraft;

        // Read by BulkCraft.Repeated so it does not re-enter CraftItem while a guest bulk-craft request is in flight.
        internal static bool HandledGuestCraft;

        protected override void BindSettings()
        {
            radius = Bind("Range", 20f, "Chests within this distance (metres) are used.", new AcceptableValueRange<float>(5f, 100f));
        }

        protected override void OnEnable()
        {
            ModNet.Register(ModOp.CraftDrainReq, OnCraftDrainRequest);
            ModNet.Register(ModOp.CraftDrainRes, OnCraftDrainResponse);
        }

        protected override void OnDisable()
        {
            ModNet.Unregister(ModOp.CraftDrainReq);
            ModNet.Unregister(ModOp.CraftDrainRes);
            pendingCraft = null;
            HandledGuestCraft = false;
        }

        private static bool Applies =>
            ModNet.CanUseHostChests && Game.LocalPlayer != null &&
            !GameModeValueManager.GetCurrentGameModeValue().playerSpecificVariables.unlimitedResources;

        private static readonly HashSet<BuildingUI_CostBox> craftingBoxes = new HashSet<BuildingUI_CostBox>();

        // Only the selected-recipe panel of the crafting menu; build, paint and cooking costs stay vanilla.
        // Only positive results are cached: GetComponentInParent skips inactive parents.
        private static bool IsCraftingBox(BuildingUI_CostBox box)
        {
            if (craftingBoxes.Contains(box)) return true;
            if (box.GetComponentInParent<SelectedRecipeBox>() == null) return false;
            craftingBoxes.Add(box);
            return true;
        }

        // The counts drive the cost boxes, which decide whether the Craft button is enabled.
        [HarmonyPatch(typeof(BuildingUI_CostBox), nameof(BuildingUI_CostBox.SetAmountInInventory))]
        private static class CountChests
        {
            private static void Postfix(BuildingUI_CostBox __instance)
            {
                if (!Applies || !IsCraftingBox(__instance)) return;
                var chests = NearbyChests.Around(radius.Value);
                if (chests.Count == 0) return;
                int extra = 0;
                foreach (var item in __instance.items)
                    if (item != null) extra += NearbyChests.Count(chests, item);
                if (extra > 0) __instance.SetAmount(__instance.amount + extra);
            }
        }

        // Guest crafts that need items from nearby chests go through one atomic host request (including Shift/Ctrl bulk
        // craft). Crafts fully covered by the guest's inventory + open chest stay synchronous and vanilla.
        [HarmonyPatch(typeof(CraftingMenu), nameof(CraftingMenu.CraftItem))]
        private static class GuestCraft
        {
            private static bool Prefix(CraftingMenu __instance)
            {
                HandledGuestCraft = false;
                if (Raft_Network.IsHost || !Applies) return true;
                var item = __instance.selectedRecipeBox != null ? __instance.selectedRecipeBox.ItemToCraft : null;
                if (item == null || item.settings_recipe == null || item.settings_recipe.NewCost == null) return true;

                int desired = 1 + (Crafting.BulkCraft.IsActive ? Crafting.BulkCraft.Extra() : 0);
                var inventory = Game.LocalPlayer.Inventory;
                if (CountLocalCrafts(inventory, item.settings_recipe.NewCost, desired) >= desired) return true;

                HandledGuestCraft = true;
                TryStartGuestCraft(__instance, item, desired, playSound: true);
                return false;
            }
        }

        // CraftingMenu.CraftItem is the only caller. Same order as vanilla (inventory, then the open chest), then the
        // nearby chests, nearest first. Every chest that changed is pushed to the other players.
        [HarmonyPatch(typeof(Inventory), nameof(Inventory.RemoveCostMultipleIncludeSecondaryInventories))]
        private static class DrainChests
        {
            private static bool Prefix(Inventory __instance, CostMultiple[] costMultiple)
            {
                if (!Raft_Network.IsHost || !Applies || __instance != Game.LocalPlayer.Inventory) return true;

                var remaining = NearbyChests.Copy(costMultiple);
                __instance.RemoveCostMultiple(remaining, manipulateCostAmount: true);
                __instance.secondInventory?.RemoveCostMultiple(remaining, manipulateCostAmount: true);
                NearbyChests.Drain(remaining, radius.Value);
                return false;
            }
        }

        // Sub-ingredient quick-craft button on recipe cost icons (e.g. crafting Rope directly inside Small Storage).
        [HarmonyPatch(typeof(BuildingUI_Costbox_Sub_Crafting), nameof(BuildingUI_Costbox_Sub_Crafting.Update))]
        private static class EnableQuickCraft
        {
            private static void Postfix(BuildingUI_Costbox_Sub_Crafting __instance)
            {
                if (!Applies || __instance.quickCraftButton == null || !__instance.quickCraftButton.gameObject.activeInHierarchy || __instance.quickCraftButton.interactable) return;
                var item = __instance.item;
                var inventory = __instance.costBox != null ? __instance.costBox.PlayerInventory : null;
                if (item == null || inventory == null || inventory != Game.LocalPlayer.Inventory) return;
                var costs = item.settings_recipe.NewCost;
                if (costs != null && costs.Length > 0 && NearbyChests.Covers(inventory, costs, radius.Value))
                    __instance.quickCraftButton.interactable = true;
            }
        }

        [HarmonyPatch(typeof(BuildingUI_Costbox_Sub_Crafting), nameof(BuildingUI_Costbox_Sub_Crafting.OnQuickCraft))]
        private static class DrainQuickCraft
        {
            private static bool Prefix(BuildingUI_Costbox_Sub_Crafting __instance)
            {
                if (!Applies || __instance.item == null || __instance.costBox == null) return true;
                var inventory = __instance.costBox.PlayerInventory;
                if (inventory == null || inventory != Game.LocalPlayer.Inventory) return true;
                var costs = __instance.item.settings_recipe.NewCost;
                if (costs == null || costs.Length == 0) return true;

                if (!Raft_Network.IsHost)
                {
                    if (CountLocalCrafts(inventory, costs, 1) >= 1) return true;
                    TryStartGuestCraft(null, __instance.item, 1, playSound: false);
                    return false;
                }

                if (!NearbyChests.Covers(inventory, costs, radius.Value)) return false;

                var remaining = NearbyChests.Copy(costs);
                inventory.RemoveCostMultiple(remaining, manipulateCostAmount: true);
                inventory.secondInventory?.RemoveCostMultiple(remaining, manipulateCostAmount: true);
                NearbyChests.Drain(remaining, radius.Value);
                inventory.AddItem(__instance.item.UniqueName, __instance.item.settings_recipe.AmountToCraft);
                return false;
            }
        }

        private static int CountLocalCrafts(Inventory inventory, CostMultiple[] costs, int limit)
        {
            var pool = new Dictionary<int, int>();
            int made = 0;
            for (; made < limit; made++)
            {
                foreach (var cost in costs)
                {
                    int need = cost.amount;
                    foreach (var item in cost.items)
                    {
                        if (item == null) continue;
                        if (!pool.TryGetValue(item.UniqueIndex, out int have))
                        {
                            have = inventory.GetItemCount(item.UniqueName);
                            if (inventory.secondInventory != null) have += inventory.secondInventory.GetItemCount(item.UniqueName);
                            pool[item.UniqueIndex] = have;
                        }
                        int take = Mathf.Min(have, need);
                        pool[item.UniqueIndex] = have - take;
                        need -= take;
                        if (need <= 0) break;
                    }
                    if (need > 0) return made;
                }
            }
            return made;
        }

        private static void TryStartGuestCraft(CraftingMenu menu, Item_Base item, int desired, bool playSound)
        {
            if (pendingCraft != null) return;
            var inventory = Game.LocalPlayer.Inventory;
            var costs = item.settings_recipe.NewCost;
            var chests = NearbyChests.Around(radius.Value);

            var localPool = new Dictionary<int, int>();
            var chestPool = new Dictionary<int, int>();
            var localUsed = new int[costs.Length];
            var chestUsed = new int[costs.Length];
            int crafts = 0;

            for (int c = 0; c < desired; c++)
            {
                var stepLocal = new Dictionary<int, int>(localPool);
                var stepChest = new Dictionary<int, int>(chestPool);
                var addLocal = new int[costs.Length];
                var addChest = new int[costs.Length];
                bool covered = true;

                for (int i = 0; i < costs.Length; i++)
                {
                    int need = costs[i].amount;
                    foreach (var ing in costs[i].items)
                    {
                        if (ing == null) continue;
                        if (!stepLocal.TryGetValue(ing.UniqueIndex, out int have))
                        {
                            have = inventory.GetItemCount(ing.UniqueName);
                            if (inventory.secondInventory != null) have += inventory.secondInventory.GetItemCount(ing.UniqueName);
                            stepLocal[ing.UniqueIndex] = have;
                        }
                        int take = Mathf.Min(have, need);
                        stepLocal[ing.UniqueIndex] = have - take;
                        addLocal[i] += take;
                        need -= take;
                        if (need <= 0) break;
                    }
                    if (need > 0)
                    {
                        foreach (var ing in costs[i].items)
                        {
                            if (ing == null) continue;
                            if (!stepChest.TryGetValue(ing.UniqueIndex, out int have))
                            {
                                have = NearbyChests.Count(chests, ing);
                                stepChest[ing.UniqueIndex] = have;
                            }
                            int take = Mathf.Min(have, need);
                            stepChest[ing.UniqueIndex] = have - take;
                            addChest[i] += take;
                            need -= take;
                            if (need <= 0) break;
                        }
                    }
                    if (need > 0)
                    {
                        covered = false;
                        break;
                    }
                }
                if (!covered) break;
                crafts++;
                localPool = stepLocal;
                chestPool = stepChest;
                for (int i = 0; i < costs.Length; i++)
                {
                    localUsed[i] += addLocal[i];
                    chestUsed[i] += addChest[i];
                }
            }

            if (crafts <= 0) return;
            var localCosts = new List<CostMultiple>();
            var chestCosts = new List<CostMultiple>();
            for (int i = 0; i < costs.Length; i++)
            {
                if (localUsed[i] > 0) localCosts.Add(new CostMultiple(costs[i].items, localUsed[i]));
                if (chestUsed[i] > 0) chestCosts.Add(new CostMultiple(costs[i].items, chestUsed[i]));
            }
            if (chestCosts.Count == 0) return;

            int reqId = ModNet.NextRequestId();
            pendingCraft = new PendingCraft
            {
                RequestId = reqId,
                Menu = menu,
                Item = item,
                Crafts = crafts,
                LocalCosts = localCosts.ToArray(),
                PlaySound = playSound,
                SentAt = Time.unscaledTime,
            };
            ModNet.SendToHost(ModOp.CraftDrainReq, w =>
            {
                w.Write(reqId);
                w.Write(radius.Value);
                NearbyChests.WriteCosts(w, chestCosts.ToArray());
            });
        }

        private static void OnCraftDrainRequest(Network_UserId sender, BinaryReader r)
        {
            if (!Raft_Network.IsHost || !Game.InWorld) return;
            int reqId = r.ReadInt32();
            float reqRadius = Mathf.Clamp(r.ReadSingle(), 5f, 100f);
            var chestCosts = NearbyChests.ReadCosts(r);

            bool ok = false;
            var remote = NearbyChests.FindPlayer(sender);
            if (remote != null)
            {
                NearbyChests.SettleFor(remote);
                var chests = NearbyChests.Around(remote.transform.position, reqRadius);
                if (NearbyChests.CoversChests(chests, chestCosts))
                {
                    NearbyChests.DrainAt(remote.transform.position, reqRadius, chestCosts);
                    ok = true;
                }
            }

            ModNet.SendTo(sender, ModOp.CraftDrainRes, w =>
            {
                w.Write(reqId);
                w.Write(ok);
            });
        }

        private static void OnCraftDrainResponse(Network_UserId sender, BinaryReader r)
        {
            if (Raft_Network.IsHost || !Game.InWorld) return;
            int reqId = r.ReadInt32();
            bool ok = r.ReadBoolean();
            if (pendingCraft == null || pendingCraft.RequestId != reqId) return;
            var req = pendingCraft;
            pendingCraft = null;

            if (!ok)
            {
                Toast.Show("Nearby chest items changed — try again");
                return;
            }

            var player = Game.LocalPlayer;
            if (player == null) return;
            var inventory = player.Inventory;
            if (req.PlaySound && req.Menu != null)
                RuntimeManager.PlayOneShotAttached(req.Menu.er_craftItem, player.gameObject);

            if (req.LocalCosts.Length > 0)
            {
                var remaining = NearbyChests.Copy(req.LocalCosts);
                inventory.RemoveCostMultiple(remaining, manipulateCostAmount: true);
                inventory.secondInventory?.RemoveCostMultiple(remaining, manipulateCostAmount: true);
            }

            int totalOut = req.Item.settings_recipe.AmountToCraft * req.Crafts;
            int stack = Mathf.Max(1, req.Item.settings_Inventory.StackSize);
            for (int left = totalOut; left > 0; left -= stack)
                inventory.AddItem(req.Item.UniqueName, Mathf.Min(stack, left));

            if (req.Menu != null && req.Menu.selectedRecipeBox != null && req.Menu.selectedRecipeBox.ItemToCraft != null)
                req.Menu.selectedRecipeBox.costCollection.ShowCost(req.Menu.selectedRecipeBox.ItemToCraft.settings_recipe.NewCost);
        }

        public override void Update()
        {
            NearbyChests.Track();
            if (pendingCraft != null && Time.unscaledTime - pendingCraft.SentAt >= RequestTimeout)
                pendingCraft = null;
        }

        // The crafting UI and the chests belong to the world scene and are rebuilt on every load.
        public override void OnWorldUnloaded()
        {
            craftingBoxes.Clear();
            pendingCraft = null;
            HandledGuestCraft = false;
            NearbyChests.Forget();
        }
    }
}
