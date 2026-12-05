using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using PlayFab.Party;
using Steamworks;
using Unity.Netcode;
using UnityEngine;

namespace RaftQoL.Core
{
    internal enum ModOp : byte
    {
        Hello = 1,
        HelloAck = 2,
        QuickDepositReq = 10,
        QuickDepositRes = 11,
        CraftDrainReq = 20,
        CraftDrainRes = 21,
        BuildDrainReq = 22,
        RefuelDrainReq = 23,
        RefillSlotReq = 30,
        RefillSlotRes = 31,
        WheelLockToggle = 40,
        WheelLockState = 41,
    }

    // Minimal opt-in mod-to-mod messaging over Raft 1.1's PlayFab transport.
    // The host never initiates custom packets: vanilla PC and console peers receive zero non-vanilla traffic.
    // A modded client sends one Hello (plus one retry) to the host on world load; once HelloAck returns, both peers
    // know co-op features can route authoritative chest requests through the host (which still syncs every peer with
    // vanilla Message_Storage_Close snapshots).
    internal static class ModNet
    {
        private const short MessageTypeId = 29401;
        private const int ProtocolVersion = 1;
        private const float HelloRetrySeconds = 2.5f;
        private const int RecvBufferSize = 16384;

        private static Harmony harmony;
        private static IntPtr recvBuffer;
        private static readonly Dictionary<ModOp, Action<Network_UserId, BinaryReader>> handlers =
            new Dictionary<ModOp, Action<Network_UserId, BinaryReader>>();
        private static readonly HashSet<ulong> knownClients = new HashSet<ulong>();

        private static int nextRequestId;
        private static int helloAttempts;
        private static float nextHelloAt;

        // True when this machine is a client and the host confirmed matching Raft QoL protocol support.
        public static bool HostSupported { get; private set; }

        public static bool CanUseHostChests => Raft_Network.IsHost || HostSupported;

        public static int NextRequestId() => ++nextRequestId;

        internal static void Install()
        {
            if (harmony != null) return;
            recvBuffer = Marshal.AllocHGlobal(RecvBufferSize);
            harmony = new Harmony($"{Plugin.Guid}.ModNet");
            harmony.CreateClassProcessor(typeof(ReceivePatch)).Patch();
            harmony.CreateClassProcessor(typeof(RemovePlayerPatch)).Patch();
            Game.WorldLoaded += OnWorldLoaded;
            Game.WorldUnloaded += OnWorldUnloaded;
            Register(ModOp.Hello, OnHello);
            Register(ModOp.HelloAck, OnHelloAck);
            if (Game.InWorld) OnWorldLoaded();
        }

        internal static void Uninstall()
        {
            Game.WorldLoaded -= OnWorldLoaded;
            Game.WorldUnloaded -= OnWorldUnloaded;
            handlers.Clear();
            ResetSession();
            if (harmony != null)
            {
                foreach (var method in harmony.GetPatchedMethods().ToList())
                    harmony.Unpatch(method, HarmonyPatchType.All, harmony.Id);
                harmony = null;
            }
            if (recvBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(recvBuffer);
                recvBuffer = IntPtr.Zero;
            }
        }

        public static void Register(ModOp op, Action<Network_UserId, BinaryReader> handler) => handlers[op] = handler;

        public static void Unregister(ModOp op) => handlers.Remove(op);

        internal static void Update()
        {
            if (!Game.InWorld || Raft_Network.IsHost || HostSupported) return;
            if (helloAttempts > 0 && helloAttempts < 2 && Time.unscaledTime >= nextHelloAt)
                SendHello();
        }

        private static void OnWorldLoaded()
        {
            ResetSession();
            if (!Raft_Network.IsHost) SendHello();
        }

        private static void OnWorldUnloaded() => ResetSession();

        private static void ResetSession()
        {
            HostSupported = false;
            knownClients.Clear();
            helloAttempts = 0;
            nextHelloAt = 0f;
        }

        private static void SendHello()
        {
            helloAttempts++;
            nextHelloAt = Time.unscaledTime + HelloRetrySeconds;
            SendToHost(ModOp.Hello, w => w.Write(ProtocolVersion));
        }

        private static void OnHello(Network_UserId sender, BinaryReader reader)
        {
            if (!Raft_Network.IsHost) return;
            int version = reader.ReadInt32();
            if (version != ProtocolVersion)
            {
                Plugin.Log.LogWarning($"[ModNet] Peer {sender} has protocol v{version}, expected v{ProtocolVersion}");
                return;
            }
            knownClients.Add((ulong)sender);
            Plugin.Log.LogInfo($"[ModNet] Co-op peer connected: {sender} (protocol v{version})");
            SendTo(sender, ModOp.HelloAck, w => w.Write(ProtocolVersion));
        }

        private static void OnHelloAck(Network_UserId sender, BinaryReader reader)
        {
            if (Raft_Network.IsHost) return;
            int version = reader.ReadInt32();
            if (version != ProtocolVersion)
            {
                Plugin.Log.LogWarning($"[ModNet] Host has protocol v{version}, expected v{ProtocolVersion}");
                return;
            }
            if (!HostSupported)
            {
                HostSupported = true;
                Plugin.Log.LogInfo($"[ModNet] Co-op sync active with host (protocol v{version})");
                Ui.Toast.Show("Raft QoL co-op sync active");
            }
        }

        public static bool SendToHost(ModOp op, Action<BinaryWriter> write)
        {
            var network = ComponentManager<Raft_Network>.Value;
            if (network == null || Raft_Network.IsHost) return false;
            return SendTo(network.HostID, op, write);
        }

        public static bool SendTo(Network_UserId target, ModOp op, Action<BinaryWriter> write)
        {
            var network = ComponentManager<Raft_Network>.Value;
            if (network == null || !target.IsValid()) return false;
            byte[] payload;
            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms))
            {
                write?.Invoke(writer);
                writer.Flush();
                payload = ms.ToArray();
            }
            var message = new ModMessage(op, payload);
            network.SendP2P(target, message, EP2PSend.k_EP2PSendReliable, NetworkChannel.Channel_Game);
            return true;
        }

        public static void WriteVector3(BinaryWriter w, Vector3 v)
        {
            w.Write(v.x);
            w.Write(v.y);
            w.Write(v.z);
        }

        public static Vector3 ReadVector3(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        private static void Dispatch(Network_UserId sender, ModOp op, byte[] payload)
        {
#if DEBUG
            Plugin.Log.LogInfo($"[ModNet] recv {op} from {sender} ({payload.Length}B)");
#endif
            if (!handlers.TryGetValue(op, out var handler)) return;
            try
            {
                using (var ms = new MemoryStream(payload, writable: false))
                using (var reader = new BinaryReader(ms))
                    handler(sender, reader);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"[ModNet] Handling {op} from {sender} failed: {e}");
            }
        }

        private sealed class ModMessage : Message
        {
            private readonly byte op;
            private readonly byte[] payload;

            public ModMessage(ModOp op, byte[] payload) : base((Messages)MessageTypeId)
            {
                this.op = (byte)op;
                this.payload = payload ?? Array.Empty<byte>();
            }

            public override void SerializeFast(FastBufferWriter writer)
            {
                base.SerializeFast(writer);
                writer.WriteByteSafe(op);
                int len = payload.Length;
                writer.WriteValueSafe(len);
                if (len > 0) writer.WriteBytesSafe(payload, len, 0);
            }
        }

        // Read PlayFabPlayer.EntityKey.Id without adding a compile-time reference to PlayFab.dll (keeps RML compatible).
        private static readonly PropertyInfo entityKeyProp = typeof(PlayFabPlayer).GetProperty("EntityKey", BindingFlags.Public | BindingFlags.Instance);
        private static FieldInfo entityKeyIdField;

        private static bool TryGetUserId(PlayFabPlayer player, out Network_UserId id)
        {
            id = default(Network_UserId);
            if (player == null || entityKeyProp == null) return false;
            var key = entityKeyProp.GetValue(player, null);
            if (key == null) return false;
            if (entityKeyIdField == null)
                entityKeyIdField = key.GetType().GetField("Id", BindingFlags.Public | BindingFlags.Instance);
            var raw = entityKeyIdField != null ? entityKeyIdField.GetValue(key) as string : null;
            if (string.IsNullOrEmpty(raw)) return false;
            id = raw;
            return true;
        }

        [HarmonyPatch(typeof(Raft_Network), nameof(Raft_Network.OnDataMessageReceived))]
        private static class ReceivePatch
        {
            private static bool Prefix(PlayFabPlayer from, IntPtr ptr, uint size)
            {
                if (ptr == IntPtr.Zero || size == 0 || from == null || recvBuffer == IntPtr.Zero) return true;
                int len = LZ4Unity.Decompress(ptr, recvBuffer, (int)size, RecvBufferSize);
                if (len < 7) return true;
                short type = Marshal.ReadInt16(recvBuffer, 0);
                if (type != MessageTypeId) return true;

                var op = (ModOp)Marshal.ReadByte(recvBuffer, 2);
                int payloadLen = Marshal.ReadInt32(recvBuffer, 3);
                if (payloadLen < 0 || 7 + payloadLen > len) return false;
                var payload = payloadLen > 0 ? new byte[payloadLen] : Array.Empty<byte>();
                if (payloadLen > 0) Marshal.Copy(IntPtr.Add(recvBuffer, 7), payload, 0, payloadLen);

                if (TryGetUserId(from, out var sender))
                    Dispatch(sender, op, payload);
                return false;
            }
        }

        [HarmonyPatch(typeof(Raft_Network), nameof(Raft_Network.RemovePlayer))]
        private static class RemovePlayerPatch
        {
            private static void Postfix(Network_UserId id) => knownClients.Remove((ulong)id);
        }
    }
}
