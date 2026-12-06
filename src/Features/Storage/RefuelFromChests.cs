using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using RaftQoL.Core;
using UnityEngine;

namespace RaftQoL.Features.Storage
{
    // Refueling grills, smelters, purifiers, cooking pots and tanks (engines, biofuel/fuel tanks) draws fuel from
    // nearby closed chests after the player's inventory. Works as a guest when the host also has Raft QoL.
    public sealed class RefuelFromChests : Feature
    {
        public override string Id => "RefuelFromChests";
        public override string Module => "Storage";
        public override string Name => "Refuel from nearby chests";
        public override string Description => "Refueling grills, smelters, purifiers, cooking pots and engines uses fuel from closed chests within range, after your inventory. Works as a guest when the host also has Raft QoL.";
        public override Authority Authority => Authority.Host;
        public override bool InVanillaPlus => true;

        private static ConfigEntry<float> radius;
        private static int checking;
        private static int draining;

        protected override void BindSettings()
        {
            radius = Bind("Range", 20f, "Chests within this distance (metres) are used.", new AcceptableValueRange<float>(5f, 100f));
        }

        private static bool Applies =>
            ModNet.CanUseHostChests && Game.LocalPlayer != null &&
            !GameModeValueManager.GetCurrentGameModeValue().playerSpecificVariables.unlimitedResources;

        protected override void OnEnable() => ModNet.Register(ModOp.RefuelDrainReq, OnRefuelDrainRequest);

        protected override void OnDisable()
        {
            ModNet.Unregister(ModOp.RefuelDrainReq);
            checking = 0;
            draining = 0;
        }

        public override void Update() => NearbyChests.Track();

        public override void OnWorldUnloaded() => NearbyChests.Forget();

        private static void OnRefuelDrainRequest(Network_UserId sender, BinaryReader r)
        {
            if (!Raft_Network.IsHost || !Game.InWorld) return;
            float reqRadius = Mathf.Clamp(r.ReadSingle(), 5f, 100f);
            var costs = NearbyChests.ReadCosts(r);
            var remote = NearbyChests.FindPlayer(sender);
            if (remote == null) return;
            NearbyChests.SettleFor(remote);
            NearbyChests.DrainAt(remote.transform.position, reqRadius, costs);
        }

        private static void DrainFuelFromChests(Item_Base item, int amount)
        {
            var costs = new[] { new CostMultiple(new[] { item }, amount) };
            if (Raft_Network.IsHost)
            {
                NearbyChests.Drain(costs, radius.Value);
            }
            else if (ModNet.HostSupported)
            {
                var toHost = NearbyChests.Copy(costs);
                NearbyChests.DrainLocalOnly(costs, radius.Value);
                ModNet.SendToHost(ModOp.RefuelDrainReq, w =>
                {
                    w.Write(radius.Value);
                    NearbyChests.WriteCosts(w, toHost);
                });
            }
        }

        // Prompt / availability checks on grills, smelters, purifiers, cooking pots and tanks.
        [HarmonyPatch]
        private static class CheckContext
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Block_CookingStand), nameof(Block_CookingStand.OnIsRayed));
                yield return AccessTools.Method(typeof(FuelNetwork), nameof(FuelNetwork.OnIsRayed));
                yield return AccessTools.Method(typeof(Tank), nameof(Tank.HandleAddFuel));
            }

            private static void Prefix() => checking++;
            private static Exception Finalizer(Exception __exception) { checking--; return __exception; }
        }

        // Consumption sites when fuel is actually inserted.
        [HarmonyPatch]
        private static class DrainContext
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Block_CookingStand), nameof(Block_CookingStand.IncrementFuel));
                yield return AccessTools.Method(typeof(FuelNetwork), nameof(FuelNetwork.AddFuel));
                yield return AccessTools.Method(typeof(Tank), nameof(Tank.ModifyTank));
            }

            private static void Prefix() => draining++;
            private static Exception Finalizer(Exception __exception) { draining--; return __exception; }
        }

        [HarmonyPatch(typeof(Inventory), nameof(Inventory.GetItemCount), typeof(Item_Base))]
        private static class CountChests
        {
            private static void Postfix(Inventory __instance, Item_Base item, ref int __result)
            {
                if (checking == 0 || __result > 0 || item == null || !Applies || __instance != Game.LocalPlayer.Inventory) return;
                if (item.MaxUses > 1) return;
                __result += NearbyChests.Count(NearbyChests.Around(radius.Value), item);
            }
        }

        // Grills, smelters, purifiers and cooking pots remove fuel via Inventory.RemoveItem(string, int).
        [HarmonyPatch(typeof(Inventory), nameof(Inventory.RemoveItem), typeof(string), typeof(int))]
        private static class DrainByItem
        {
            private static bool Prefix(Inventory __instance, string uniqueItemName, int amount)
            {
                if (draining == 0 || amount <= 0 || !Applies || __instance != Game.LocalPlayer.Inventory) return true;
                int inInv = __instance.GetItemCount(uniqueItemName);
                if (inInv >= amount) return true;
                var item = ItemManager.GetItemByName(uniqueItemName);
                if (item == null || item.MaxUses > 1) return true;

                if (inInv > 0)
                {
                    draining--;
                    try { __instance.RemoveItem(uniqueItemName, inInv); }
                    finally { draining++; }
                }
                DrainFuelFromChests(item, amount - inInv);
                return false;
            }
        }

        // Engines and fuel tanks remove defaultFuelToAdd via Inventory.RemoveItemUses(string, int, bool).
        [HarmonyPatch(typeof(Inventory), nameof(Inventory.RemoveItemUses), typeof(string), typeof(int), typeof(bool))]
        private static class DrainByUses
        {
            private static bool Prefix(Inventory __instance, string uniqueItemName, int usesToRemove)
            {
                if (draining == 0 || usesToRemove <= 0 || !Applies || __instance != Game.LocalPlayer.Inventory) return true;
                if (__instance.GetItemCount(uniqueItemName) > 0) return true;
                var item = ItemManager.GetItemByName(uniqueItemName);
                if (item == null || item.MaxUses > 1) return true;

                DrainFuelFromChests(item, usesToRemove);
                return false;
            }
        }
    }
}
