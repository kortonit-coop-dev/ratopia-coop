using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using UnityEngine;

namespace RatopiaCoop.Sync
{
    public partial class WorldSyncManager
    {
        private float _nextWater, _nextMapObjects, _nextEvents, _nextFullWater;
        private Dictionary<Vector2Int, (int volume, int hour)> _water = new(), _scanWater = new();
        private readonly List<Vector2Int> _waterChanges = new();
        private readonly HashSet<Vector2Int> _seenWater = new();
        private readonly Dictionary<(MapObjName, Vector2Int), MapObj> _localObjects = new();
        private int _waterSeq, _readingWater;
        private bool _acceptWater;
        private byte[]? _lastEvents;

        internal void ResetEnvironment()
        {
            _nextWater = _nextMapObjects = _nextEvents = _nextFullWater = 0f;
            _water.Clear();
            _scanWater.Clear();
            _localObjects.Clear();
            _seenWater.Clear();
            _lastEvents = null;
            _acceptWater = false;
            _lastBuildingFullBatch = float.NegativeInfinity;
        }

        private void UpdateEnvironment()
        {
            if (SaveTransferManager.IsWorldLoading || GameMgr.Instance?._TileMgr == null) return;
            float now = Time.unscaledTime;
            if (now >= _nextWater)
            {
                _nextWater = now + 0.5f;
                bool full = now >= _nextFullWater;
                if (full) _nextFullWater = now + 20f;
                try { SendWater(full); }
                catch (Exception ex) { Plugin.Log.LogError($"[Water] {ex}"); }
            }
            if (now >= _nextMapObjects)
            {
                _nextMapObjects = now + 1f;
                try { SendObjects(); }
                catch (Exception ex) { Plugin.Log.LogError($"[MapObjects] {ex}"); }
            }
            if (now >= _nextEvents)
            {
                _nextEvents = now + 1f;
                try { SendEvents(); }
                catch (Exception ex) { Plugin.Log.LogError($"[RandomEvents] {ex}"); }
            }
        }

        private void SendWater(bool full)
        {
            var tiles = GameMgr.Instance._TileMgr;
            if (tiles.List_Water == null) return;
            _scanWater.Clear();
            _waterChanges.Clear();
            foreach (var t in tiles.List_Water)
            {
                if (t == null || !t.IsWater || t.IsDestroy || t.m_Resource <= 0 ||
                    tiles.GetWaterTile(t.m_X, t.m_Y) != t) continue;
                var pos = new Vector2Int(t.m_X, t.m_Y);
                _scanWater[pos] = (t.m_Resource, t.m_UpdateHour);
            }
            foreach (var cell in _scanWater)
                if (full || !_water.TryGetValue(cell.Key, out var old) || old != cell.Value)
                    _waterChanges.Add(cell.Key);
            if (!full)
                foreach (var pos in _water.Keys)
                    if (!_scanWater.ContainsKey(pos)) _waterChanges.Add(pos);
            (_water, _scanWater) = (_scanWater, _water);
            int total = _waterChanges.Count;
            if (!full && total == 0) return;
            ++_waterSeq;
            const int limit = 100;
            for (int offset = 0; offset < Math.Max(1, total); offset += limit)
            {
                int count = Math.Min(limit, total - offset);
                var w = new NetDataWriter();
                w.Put(_waterSeq);
                w.Put(full);
                w.Put(offset == 0);
                w.Put(offset + count == total);
                w.Put((byte)count);
                for (int i = 0; i < count; ++i)
                {
                    var p = _waterChanges[offset + i];
                    _water.TryGetValue(p, out var cell);
                    w.Put((short)p.x);
                    w.Put((short)p.y);
                    w.Put((byte)cell.volume);
                    w.Put(cell.hour);
                }
                CoopNetManager.Instance.SendPacket(PacketType.WaterCells, w);
            }
        }

        private void ReceiveWater(NetDataReader r)
        {
            var tiles = GameMgr.Instance?._TileMgr;
            if (tiles == null || r.AvailableBytes < 8) return;
            int seq = r.GetInt();
            bool full = r.GetBool(), first = r.GetBool(), last = r.GetBool();
            int count = r.GetByte();
            if (first) { _seenWater.Clear(); _readingWater = seq; _acceptWater = true; }
            if (!_acceptWater || seq != _readingWater || r.AvailableBytes != count * 9)
            {
                _acceptWater = false;
                return;
            }
            try
            {
                IsApplyingRemoteTile = true;
                for (int i = 0; i < count; i++)
                {
                    int x = r.GetShort(), y = r.GetShort(), amount = r.GetByte(), hour = r.GetInt();
                    if (!tiles.IsInsideMap(x, y)) continue;
                    var tile = tiles.GetWaterTile(x, y);
                    if (amount == 0)
                    {
                        if (tile != null && !tile.IsDestroy) InvokeDestroyTile(tile, false);
                        continue;
                    }
                    if (full) _seenWater.Add(new Vector2Int(x, y));
                    if (tile == null)
                    {
                        if (y > 0) tiles.MakeWaterTile(amount, new Vector2(x, y), hour);
                    }
                    else if (!tile.IsDestroy)
                    {
                        tile.m_UpdateHour = hour;
                        if (tile.m_Resource != amount) tile.WaterSizeUpdate(amount - tile.m_Resource);
                    }
                }
                if (!last) return;
                _acceptWater = false;
                if (full)
                {
                    foreach (var t in tiles.List_Water.ToArray())
                        if (t != null && t.IsWater && !t.IsDestroy && tiles.GetWaterTile(t.m_X, t.m_Y) == t &&
                            !_seenWater.Contains(new Vector2Int(t.m_X, t.m_Y))) InvokeDestroyTile(t, false);
                }
            }
            catch { _acceptWater = false; throw; }
            finally { IsApplyingRemoteTile = false; }
        }

        private void SendObjects()
        {
            var list = GameMgr.Instance._MapObjMgr?.List_MapObj;
            if (list == null) return;
            var w = new NetDataWriter();
            int count = 0;
            foreach (var obj in list)
            {
                if (obj == null || obj.m_Info == null || obj.m_CurHp <= 0f) continue;
                w.Put((int)obj.m_Info.m_Name);
                w.Put(obj.m_TilePos.x);
                w.Put(obj.m_TilePos.y);
                w.Put(obj.m_ID);
                w.Put(obj.m_CurHp);
                w.Put(obj.m_MaxHp);
                count++;
            }
            var packet = new NetDataWriter();
            packet.Put(count);
            packet.Put(w.Data, 0, w.Length);
            CoopNetManager.Instance.SendPacket(PacketType.MapObjects, packet);
        }

        private void ReceiveObjects(NetDataReader r)
        {
            var g = GameMgr.Instance;
            var mgr = g?._MapObjMgr;
            if (g == null || mgr?.List_MapObj == null || r.AvailableBytes < 4) return;
            int count = r.GetInt();
            if (count < 0 || count != r.AvailableBytes / 24 || r.AvailableBytes % 24 != 0) return;
            _localObjects.Clear();
            foreach (var obj in mgr.List_MapObj)
                if (obj != null && obj.m_Info != null) _localObjects[(obj.m_Info.m_Name, obj.m_TilePos)] = obj;
            for (int i = 0; i < count; i++)
            {
                var name = (MapObjName)r.GetInt();
                var pos = new Vector2Int(r.GetInt(), r.GetInt());
                int id = r.GetInt();
                float hp = r.GetFloat(), max = r.GetFloat();
                if (!g._TileMgr.IsInsideMap(pos.x, pos.y)) continue;
                if (!_localObjects.TryGetValue((name, pos), out var obj))
                    obj = mgr.MakeMapObj(name, pos, false);
                if (obj == null) continue;
                _localObjects.Remove((name, pos));
                obj.m_ID = id;
                if (hp == obj.m_CurHp && max == obj.m_MaxHp) continue;
                obj.m_CurHp = hp;
                obj.m_MaxHp = max;
                if (obj.m_UnitHP != null && max > 0f)
                {
                    obj.m_UnitHP.UpdateHp(hp / max);
                    obj.HpShowUp();
                }
                if (g._OverView?.m_MapObj == obj) g._OverView.MapObjHpTxt_Update();
            }
            foreach (var stale in _localObjects.Values)
                if (stale != null && stale.m_CurHp > 0f) stale.Demolition(false);
            _localObjects.Clear();
        }

        private static void PutIds(NetDataWriter w, IList<int>? ids)
        {
            w.Put(ids?.Count ?? 0);
            if (ids != null) foreach (int id in ids) w.Put(id);
        }

        private static List<int> ReadIds(NetDataReader r)
        {
            int count = r.GetInt();
            if (count < 0 || count > r.AvailableBytes / 4) throw new FormatException("Incomplete ID list");
            var list = new List<int>(count);
            for (int i = 0; i < count; ++i) list.Add(r.GetInt());
            return list;
        }

        private static void PutTimers(NetDataWriter w, Dictionary<int, int> timers)
        {
            w.Put(timers.Count);
            foreach (var pair in timers) { w.Put(pair.Key); w.Put(pair.Value); }
        }

        private static Dictionary<int, int> ReadTimers(NetDataReader r)
        {
            var timers = new Dictionary<int, int>();
            int count = r.GetInt();
            if (count < 0 || count > r.AvailableBytes / 8) throw new FormatException("Incomplete event timers");
            for (int i = 0; i < count; i++) timers.Add(r.GetInt(), r.GetInt());
            return timers;
        }

        private void SendEvents()
        {
            var mgr = GameMgr.Instance._RandEventMgr;
            if (mgr == null) return;
            var w = new NetDataWriter();
            PutIds(w, mgr.List_RunEventIndex);
            PutIds(w, mgr.List_UsedEventIndex);
            PutIds(w, mgr.List_FirstEventIndex);
            PutIds(w, mgr.List_EventCitizen);
            PutTimers(w, mgr.Dic_CoolTimeEvent);
            PutTimers(w, mgr.Dic_ExcludeEvent);
            w.Put(mgr.IsGreedCheck);
            w.Put(mgr.Dic_EventResults.Count);
            foreach (var entry in mgr.Dic_EventResults)
            {
                w.Put(entry.Key);
                w.Put(entry.Value.SelectIndex);
                w.Put(entry.Value.HourTime);
                PutIds(w, entry.Value.CitizenID);
            }
            if (_lastEvents != null && w.Data.AsSpan(0, w.Length).SequenceEqual(_lastEvents)) return;
            _lastEvents = w.CopyData();
            CoopNetManager.Instance.SendPacket(PacketType.RandomEvents, w);
        }

        private void ReceiveEvents(NetDataReader r)
        {
            var mgr = GameMgr.Instance?._RandEventMgr;
            if (mgr == null) return;
            var running = ReadIds(r);
            var used = ReadIds(r);
            var first = ReadIds(r);
            var citizens = ReadIds(r);
            var timers = ReadTimers(r);
            var exclude = ReadTimers(r);
            bool greedy = r.GetBool();
            var results = new Dictionary<int, ClearedRandEventInfo>();
            int count = r.GetInt();
            if (count < 0 || count > r.AvailableBytes / 16) return;
            for (int i = 0; i < count; ++i)
            {
                int id = r.GetInt();
                results.Add(id, new ClearedRandEventInfo
                {
                    SelectIndex = r.GetInt(), HourTime = r.GetInt(), CitizenID = ReadIds(r).ToArray()
                });
            }
            if (r.AvailableBytes != 0) return;
            // Do not open the choice UI or execute rewards a second time on the client.
            foreach (int id in running)
                if (!mgr.List_RunEventIndex.Contains(id)) NotifyEvent(id, null);
            foreach (var entry in results)
                if (!mgr.Dic_EventResults.TryGetValue(entry.Key, out var old) ||
                    old.HourTime != entry.Value.HourTime || old.SelectIndex != entry.Value.SelectIndex)
                    NotifyEvent(entry.Key, entry.Value.SelectIndex);
            mgr.List_RunEventIndex = running;
            mgr.List_UsedEventIndex = used;
            mgr.List_FirstEventIndex = first;
            mgr.List_EventCitizen = citizens;
            mgr.Dic_CoolTimeEvent = timers;
            mgr.Dic_ExcludeEvent = exclude;
            mgr.Dic_EventResults = results;
            mgr.IsGreedCheck = greedy;
        }

        private static void NotifyEvent(int id, int? choice)
        {
            var info = GameMgr.Instance._DB_Mgr?.List_RandEventDB?.Find(e => e.Index == id);
            string label = info?.Name ?? $"#{id}";
            ChatManager.Instance?.AddMessage("SYSTEM", choice.HasValue ?
                $"Event {label} — host choice {choice.Value + 1}" : $"Event {label}");
        }
    }
}
