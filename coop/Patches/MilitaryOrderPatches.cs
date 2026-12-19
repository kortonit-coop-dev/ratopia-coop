using System;
using HarmonyLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;
using UnityEngine;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch]
    internal static class MilitaryOrderPatches
    {
        private static int? _applyingStation;

        private static bool Active => CoopNetManager.Instance?.IsConnected == true &&
            !SaveTransferManager.IsWorldLoading;

        [HarmonyPatch(typeof(AssembleListUI), nameof(AssembleListUI.GetCurAssembleIndex))]
        [HarmonyPrefix]
        private static bool Selection(ref int __result)
        {
            if (!Active || !_applyingStation.HasValue) return true;
            __result = _applyingStation.Value;
            return false;
        }

        [HarmonyPatch(typeof(AssembleListUI), nameof(AssembleListUI.SetOrder))]
        [HarmonyPrefix]
        private static bool SetOrder(int _order)
        {
            // MiningBox creates the pin immediately before SetOrder.
            return !Active || !CoopNetManager.Instance.IsClient || (_order != 52 && _order != 53);
        }

        [HarmonyPatch(typeof(MovePin), nameof(MovePin.MovePinSet))]
        [HarmonyPrefix]
        private static bool Move(MovePin __instance, Vector2 _t_pos) =>
            SendPin(52, _t_pos, __instance.Destroy);

        [HarmonyPatch(typeof(DefendPin), nameof(DefendPin.MovePinSet))]
        [HarmonyPrefix]
        private static bool Defend(DefendPin __instance, Vector2 _t_pos) =>
            SendPin(53, _t_pos, __instance.Destroy);

        private static bool SendPin(byte order, Vector2 target, Action release)
        {
            if (!Active || _applyingStation.HasValue) return true;
            try
            {
                var game = GameMgr.Instance;
                int id = game.m_AssembleListUI.GetCurAssembleIndex();
                if (id == -1 || !game._TileMgr.CanI_StandBlock(target, 2)) return true;
                var station = game._BuildingMgr.List_AssembleStation.Find(b => b != null && b.m_ID == id);
                if (id != 0 && station == null) return true;
                var writer = new NetDataWriter();
                writer.Put(order);
                writer.Put(target.x);
                writer.Put(target.y);
                writer.Put(id == 0);
                writer.Put(station != null ? station.Pos_Tile.x : 0f);
                writer.Put(station != null ? station.Pos_Tile.y : 0f);
                CoopNetManager.Instance.SendPacket(PacketType.MilitaryOrder, writer);
                if (CoopNetManager.Instance.IsHost) return true;
                release();
                return false;
            }
            catch (Exception ex) { Plugin.Log.LogError($"[MilitaryOrder] {ex}"); return true; }
        }

        internal static void Receive(NetDataReader reader)
        {
            if (!Active || reader.AvailableBytes != 18) return;
            byte order = reader.GetByte();
            if (order != 52 && order != 53) return;
            var target = new Vector2(reader.GetFloat(), reader.GetFloat());
            bool all = reader.GetBool();
            var location = new Vector2(reader.GetFloat(), reader.GetFloat());
            var game = GameMgr.Instance;
            if (game?._TileMgr == null || !game._TileMgr.IsInsideMap(Mathf.RoundToInt(target.x), Mathf.RoundToInt(target.y)) ||
                !game._TileMgr.CanI_StandBlock(target, 2)) return;
            var stations = game._BuildingMgr.List_AssembleStation;
            var selected = all ? null : stations.Find(b => b != null && b.Pos_Tile == location);
            if (!all && selected == null) return;
            try
            {
                _applyingStation = all ? 0 : selected!.m_ID;
                if (order == 52)
                    game._PoolMgr.Pool_MovePin.GetNextObj().GetComponent<MovePin>().MovePinSet(target);
                else
                    game._PoolMgr.Pool_DefendPin.GetNextObj().GetComponent<DefendPin>().MovePinSet(target);
                if (CoopNetManager.Instance.IsHost)
                {
                    foreach (var b in stations)
                        if (b != null && (all || b == selected)) b.m_AssembleInfo?.ProductSelect(order);
                    game._T_UnitMgr.MovePineSelfCheck();
                    game._T_UnitMgr.DefendPineSelfCheck();
                    var ack = new NetDataWriter();
                    ack.Put(order);
                    ack.Put(target.x);
                    ack.Put(target.y);
                    ack.Put(all);
                    ack.Put(location.x);
                    ack.Put(location.y);
                    CoopNetManager.Instance.SendPacket(PacketType.MilitaryOrder, ack);
                }
            }
            finally { _applyingStation = null; }
        }
    }
}
