using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;
using UnityEngine;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch(typeof(Tech_RPInfo))]
    public static class ResearchPatches
    {
        private static bool _isSyncingResearch;

        private static bool IsJoinedClient => CoopNetManager.Instance?.IsConnected == true &&
            CoopNetManager.Instance.IsClient && !SaveTransferManager.IsWorldLoading;

        [HarmonyPatch(typeof(ResearchUI), nameof(ResearchUI.UpdateUpgradeNode))]
        [HarmonyPrefix]
        public static bool AdvanceQueue() => !IsJoinedClient;

        [HarmonyPatch(nameof(Tech_RPInfo.UpgradBtn))]
        [HarmonyPrefix]
        public static bool RequestUpgrade(Tech_RPInfo __instance)
        {
            if (!IsJoinedClient) return true;
            try
            {
                var ui = GameMgr.Instance?._ResearchUI;
                var node = ui?.m_SelecNode;
                if (ui == null || node?.m_Info == null || !node.m_Info.IsLock || __instance.m_IsEmpty ||
                    !__instance.Obj_UpgradeBtn.activeSelf) return false;
                if (!ui.IsDesk && !GameMgr.Instance!._T_UnitMgr.m_Queen.IsExistQueenAbility(Res_Ability.OQ_RemoteResearch))
                    return true; // Let the game display its desk requirement.
                var info = node.m_Info;
                bool cancel = Queue(ui, ui.m_ResearchType).Exists(n => n.IsSame(info));
                if (!cancel && !node.IsCanAddUpgradeList()) return false;
                var writer = new NetDataWriter();
                writer.Put((byte)ui.m_ResearchType);
                writer.Put(info.Index);
                writer.Put(info.Category);
                writer.Put(info.Tech_Name1);
                writer.Put(cancel);
                CoopNetManager.Instance.SendPacket(PacketType.ResearchRequest, writer);
            }
            catch (System.Exception ex) { Plugin.Log.LogError($"[Research] Request failed: {ex}"); }
            return false;
        }

        private static System.Collections.Generic.List<UpgradeNode> Queue(ResearchUI ui, ResearchUI.ResearchType branch) =>
            branch == ResearchUI.ResearchType.Basic ? ui.List_UpgradeNode :
            branch == ResearchUI.ResearchType.Science ? ui.List_UpgradeNodeByScience : ui.List_UpgradeNodeByMagician;

        private static System.Collections.Generic.List<TechInfo>? Database(ResearchUI.ResearchType branch)
        {
            var db = GameMgr.Instance!._DB_Mgr;
            return branch == ResearchUI.ResearchType.Basic ? db.List_Tech_DB :
                branch == ResearchUI.ResearchType.Science ? db.List_ScientistTech_DB :
                branch == ResearchUI.ResearchType.Magic ? db.List_MagicianTech_DB : null;
        }

        internal static void ProcessRequest(NetDataReader reader)
        {
            if (reader.AvailableBytes != 14 || GameMgr.Instance?._ResearchUI == null) return;
            var ui = GameMgr.Instance._ResearchUI;
            var branch = (ResearchUI.ResearchType)reader.GetByte();
            var database = Database(branch);
            int index = reader.GetInt(), category = reader.GetInt(), name = reader.GetInt();
            bool cancel = reader.GetBool();
            if (database == null) return;
            var info = database.Find(t => t.Category == category && t.Index == index && t.Tech_Name1 == name);
            if (info == null || !info.IsLock) return;
            var queue = Queue(ui, branch);
            int existing = queue.FindIndex(n => n.IsSame(info));
            if (cancel != (existing >= 0)) return; // repeated clicks are idempotent

            // The host may have a different page open. Never change its selected node or tree.
            bool Ready(TechInfo item)
            {
                foreach (int need in item.List_NeedIndex)
                {
                    var dependency = database.Find(t => t.Category == item.Category && t.Index == need);
                    if (dependency != null && dependency.IsLock && !queue.Exists(n => n.IsSame(dependency))) return false;
                }
                return true;
            }
            if (cancel)
            {
                queue.RemoveAt(existing);
                ui.PointUp(info.Point);
                for (int i = 0; i < queue.Count;)
                {
                    var q = queue[i];
                    var other = database.Find(t => q.IsSame(t));
                    if (other == null || Ready(other)) { i++; continue; }
                    queue.RemoveAt(i);
                    ui.PointUp(other.Point);
                }
                if (existing == 0 && queue.Count > 0) queue[0].Refresh();
            }
            else
            {
                if (!Ready(info)) return;
                bool religion = branch == ResearchUI.ResearchType.Magic && name == 1;
                Religion faith = category == 0 ? Religion.Dark : Religion.Sun;
                if (religion)
                {
                    if (GameMgr.Instance._T_UnitMgr.GetReligionNum(faith) < info.Point) return;
                }
                else if (queue.Count >= 3 || ui.m_Point < info.Point) return;
                if (name == 1)
                {
                    ui.m_Tech_RPInfo.NowUpgradeNode(info);
                    if (religion) GameMgr.Instance._T_UnitMgr.RewriteReligionBuff(faith);
                }
                else
                {
                    queue.Add(new UpgradeNode(info));
                    ui.PointUp(-info.Point);
                }
            }
            if (branch == ResearchUI.ResearchType.Magic)
                GameMgr.Instance._BuildingMgr.List_Building.Find(b => b?.m_Info?.Name == BuildingName.MagicianTable)
                    ?.Building_Update2(queue.Count == 0 ? -1 : queue[0].m_Category);
            ui.m_ResearchingGroup?.ResearchingGroupSet();
            ui.NodeUpdate();
            ui.LineUpdate();
        }

        [HarmonyPatch(nameof(Tech_RPInfo.NowUpgradeNode), typeof(TechInfo))]
        [HarmonyPostfix]
        public static void NowUpgradeNode_Postfix(TechInfo _info)
        {
            if (_isSyncingResearch || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (GameMgr.Instance?._TileMgr != null && GameMgr.Instance._TileMgr.m_GameLoading) return;

            if (_info != null)
            {
                try
                {
                    _isSyncingResearch = true;
                    NetDataWriter writer = new NetDataWriter();
                    var db = GameMgr.Instance!._DB_Mgr;
                    var branch = db.List_ScientistTech_DB.Contains(_info) ? ResearchUI.ResearchType.Science :
                        db.List_MagicianTech_DB.Contains(_info) ? ResearchUI.ResearchType.Magic : ResearchUI.ResearchType.Basic;
                    writer.Put((byte)branch);
                    writer.Put(_info.Index);
                    writer.Put(_info.Category);
                    writer.Put(_info.Tech_Name1);
                    CoopNetManager.Instance.SendPacket(PacketType.ResearchUnlock, writer, DeliveryMethod.ReliableOrdered);
                }
                finally
                {
                    _isSyncingResearch = false;
                }

                if (CoopNetManager.Instance.IsHost)
                {
                    EconomySyncManager.Instance?.ForceSyncResearchQueues();
                }
            }
        }

        public static void ApplyRemoteResearch(ResearchUI.ResearchType branch, int techIndex, int category, int techName1)
        {
            if (SaveTransferManager.IsWorldLoading) return;
            if (GameMgr.Instance == null || GameMgr.Instance._ResearchUI == null || GameMgr.Instance._DB_Mgr == null) return;
            var researchUI = GameMgr.Instance._ResearchUI;
            var db = GameMgr.Instance!._DB_Mgr;

            TechInfo? info = FindTechInfo(Database(branch), techIndex, category, techName1);

            if (info == null || !info.IsLock) return;

            try
            {
                _isSyncingResearch = true;
                researchUI.m_Tech_RPInfo?.NowUpgradeNode(info);
                var targetNode = researchUI.List_TechNode?.Find(n => n != null && n.m_Info == info);
                targetNode?.TechNodeUpdate();
                researchUI.LineUpdate();
                researchUI.NodeUpdate();
            }
            finally
            {
                _isSyncingResearch = false;
            }
        }

        private static TechInfo? FindTechInfo(System.Collections.Generic.List<TechInfo>? list, int index, int category, int name1)
        {
            if (list == null) return null;
            return list.Find(x => x != null && x.Index == index &&
                (category < 0 || x.Category == category) &&
                (name1 < 0 || x.Tech_Name1 == name1));
        }

        [HarmonyPatch(typeof(ProsRewardUI), nameof(ProsRewardUI.ApplyRewardInfo), typeof(ProsRewardInfo), typeof(bool))]
        [HarmonyPostfix]
        public static void ProsRewardUI_ApplyRewardInfo_Postfix(bool _loading)
        {
            if (_loading || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            EconomySyncManager.Instance?.ForceSyncProsRewards();
        }
    }
}
