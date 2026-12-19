using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.Serialization.Formatters.Binary;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using UnityEngine;
using UnityEngine.SceneManagement;
using Utility;
using Utility.Data;
using Utility.IO;
using Utility.UI;

namespace RatopiaCoop.Sync
{
    public class SaveTransferManager : MonoBehaviour
    {
        public static SaveTransferManager Instance { get; private set; } = null!;

        public const int CHUNK_SIZE = 16384; // 16 KB chunks

        public bool IsTransferring { get; private set; }
        public bool IsSuppressingPauseSync { get; private set; }
        public float TransferProgress { get; private set; } // 0.0 - 1.0
        public string StatusMessage { get; private set; } = string.Empty;

        private byte[]? _clientReceiveBuffer;
        private int _totalBytesExpected;
        private int _totalChunksExpected;
        private int _chunksReceived;
        private float _transferDeadline;
        private const float TRANSFER_TIMEOUT_SECONDS = 120f;

        /// <summary>
        /// True while the Client has loaded (or is loading) a Host world and until returning to the Main Menu.
        /// Used by ClientWorldSavePatches to prevent overwriting Client local saves.
        /// </summary>
        public static bool IsClientWorld { get; private set; }

        public static void SetClientWorld(bool value)
        {
            IsClientWorld = value;
        }

        /// <summary>
        /// Pinned host world data on the Client until LoadingSceneMgr and LoadMgr.LoadSettingC finish.
        /// Prevents concurrent main-menu Resume/Load callbacks from overwriting SaveLoadAsyncData.
        /// </summary>
        public static D_Data? PendingClientWorldData { get; private set; }
        public static string? PendingClientWorldPath { get; private set; }
        public static bool IsApplyingCoopSceneTransition { get; private set; }

        public static bool HasPendingClientLoad =>
            PendingClientWorldData != null &&
            CoopNetManager.Instance != null &&
            CoopNetManager.Instance.IsClientActive;

        public static void ClearPendingClientWorld()
        {
            PendingClientWorldData = null;
            PendingClientWorldPath = null;
            IsApplyingCoopSceneTransition = false;
        }

        /// <summary>
        /// Ensures SaveLoadAsyncData, PlayDataMgr, and LoadingSceneMgr stay pinned to the downloaded host world.
        /// </summary>
        public static bool EnforcePendingClientWorldData(string source)
        {
            if (!HasPendingClientLoad || PendingClientWorldData == null) return false;
            bool fixedMismatch = false;

            if (!ReferenceEquals(SaveLoadAsyncData.Data, PendingClientWorldData) || SaveLoadAsyncData.IsFileLoading)
            {
                Plugin.Log.LogWarning($"[SaveTransferManager] Re-enforcing host world in SaveLoadAsyncData at {source} (IsFileLoading={SaveLoadAsyncData.IsFileLoading}, sameRef={ReferenceEquals(SaveLoadAsyncData.Data, PendingClientWorldData)}).");
                SaveLoadAsyncData.Data = PendingClientWorldData;
                SaveLoadAsyncData.FilePath = PendingClientWorldPath ?? string.Empty;
                SaveLoadAsyncData.Message = SaveLoadConfigure.TypeSaveLoadResult.Success;
                SaveLoadAsyncData.IsFileLoading = false;
                fixedMismatch = true;
            }

            if (PlayDataMgr.Instance != null &&
                (!ReferenceEquals(PlayDataMgr.Instance.m_GameData, PendingClientWorldData) ||
                 !PlayDataMgr.Instance.IsLoadGame ||
                 PlayDataMgr.Instance.IsSpaceOut))
            {
                Plugin.Log.LogWarning($"[SaveTransferManager] Re-enforcing host world in PlayDataMgr at {source} (IsLoadGame={PlayDataMgr.Instance.IsLoadGame}, IsSpaceOut={PlayDataMgr.Instance.IsSpaceOut}, sameRef={ReferenceEquals(PlayDataMgr.Instance.m_GameData, PendingClientWorldData)}).");
                PlayDataMgr.Instance.LoadData(PendingClientWorldData);
                PlayDataMgr.Instance.m_SO_Data = null;
                PlayDataMgr.Instance.IsSpaceOut = false;
                PlayDataMgr.Instance.IsLoadGame = true;
                fixedMismatch = true;
            }

            if (LoadingSceneMgr.IsNewGame || LoadingSceneMgr.Str_NextScene != SceneConfigure.SCENE_GAME)
            {
                LoadingSceneMgr.Str_NextScene = SceneConfigure.SCENE_GAME;
                LoadingSceneMgr.IsNewGame = false;
                fixedMismatch = true;
            }

            return fixedMismatch;
        }

        /// <summary>
        /// Universal guard for all world/tile/blueprint/research hooks:
        /// returns true whenever save transfer, map generation, or save loading is in progress.
        /// </summary>
        public static bool IsWorldLoading
        {
            get
            {
                if (Instance != null && Instance.IsTransferring)
                    return true;
                if (HasPendingClientLoad)
                    return true;
                if (PlayDataMgr.Instance != null && PlayDataMgr.Instance.IsLoadGame)
                    return true;
                var tileMgr = GameMgr.Instance?._TileMgr;
                if (tileMgr != null && (tileMgr.m_MapLoading || tileMgr.m_GameLoading || tileMgr.m_MapInit))
                    return true;
                return false;
            }
        }

        private void Awake()
        {
            if (Instance == null)
            {
                Instance = this;
                DontDestroyOnLoad(gameObject);
            }
            else if (Instance != this)
            {
                Destroy(this);
            }
        }

        private void Start()
        {
            if (CoopNetManager.Instance != null)
            {
                CoopNetManager.Instance.OnPacketReceivedEvent += HandlePacket;
                CoopNetManager.Instance.OnConnectedEvent += HandleConnected;
                CoopNetManager.Instance.OnDisconnectedEvent += HandleDisconnected;
            }
        }

        private int _transferId;
        private bool _clockCaptured;
        private bool _previousPause;
        private float _previousScale;
        private const int MaxSnapshotBytes = 256 * 1024 * 1024;

        internal static bool CanHost => SceneManager.GetActiveScene().name == SceneConfigure.SCENE_GAME &&
            !IsClientWorld && !IsWorldLoading && PlayDataMgr.Instance?.m_GameData != null &&
            GameMgr.Instance?._T_UnitMgr?.m_Queen != null && GameMgr.Instance._SysMgr != null;

        internal static bool ValidHeader(int bytes, int chunks) =>
            bytes > 0 && bytes <= MaxSnapshotBytes && chunks == 1 + (bytes - 1) / CHUNK_SIZE;

        internal static bool ValidChunk(int bytes, int received, int index, int size, int remaining) =>
            index == received && index >= 0 && index < 1 + (bytes - 1) / CHUNK_SIZE &&
            size == Math.Min(CHUNK_SIZE, bytes - index * CHUNK_SIZE) && size == remaining;

        private void CaptureClock()
        {
            if (_clockCaptured) return;
            _previousPause = GameMgr.Instance?._SysMgr?.IsGamePause() == true || Time.timeScale <= 0f;
            _previousScale = Time.timeScale;
            _clockCaptured = true;
        }

        private void RestoreClock(bool notify)
        {
            if (!_clockCaptured) return;
            _clockCaptured = false;
            bool paused = _previousPause || QueenSyncManager.Instance?.IsDefeated == true;
            float scale = paused ? 0f : _previousScale;
            IsSuppressingPauseSync = true;
            try
            {
                var sys = GameMgr.Instance?._SysMgr;
                if (sys != null && sys.IsGamePause() != paused) sys.SystemPause(paused);
                Time.timeScale = scale;
                if (notify)
                {
                    var writer = new NetDataWriter();
                    writer.Put(paused);
                    writer.Put(scale);
                    CoopNetManager.Instance.SendPacket(PacketType.GamePause, writer);
                }
            }
            finally { IsSuppressingPauseSync = false; }
        }

        internal void ClientClockReceived()
        {
            if (!IsTransferring) _clockCaptured = false;
        }

        private void FailTransfer(string reason)
        {
            Plugin.Log.LogError($"[SaveTransferManager] {reason}");
            StatusMessage = reason;
            IsTransferring = false;
            _clientReceiveBuffer = null;
            ClearPendingClientWorld();
            CoopNetManager.Instance?.AbortSession(reason);
            RestoreClock(false);
        }

        private void Update()
        {
            if (IsTransferring && Time.realtimeSinceStartup > _transferDeadline)
                FailTransfer("World transfer timed out.");
        }

        private void HandleConnected()
        {
            if (CoopNetManager.Instance.IsHost)
            {
                Plugin.Log.LogInfo("[SaveTransferManager] Client connected. Pausing world and preparing in-memory save transfer...");
                StartHostSaveTransfer();
            }
            else
            {
                IsTransferring = true;
                _transferDeadline = Time.realtimeSinceStartup + TRANSFER_TIMEOUT_SECONDS;
                StatusMessage = "Waiting for world snapshot...";
            }
        }

        private void HandleDisconnected()
        {
            StopAllCoroutines();
            TransferProgress = 0f;
            IsTransferring = false;
            IsSuppressingPauseSync = false;
            _clientReceiveBuffer = null;
            _totalBytesExpected = 0;
            _totalChunksExpected = 0;
            _chunksReceived = 0;
            ClearPendingClientWorld();
            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "GameScene")
            {
                IsClientWorld = false;
            }
            // Ensure world is unpaused on Host if client disconnects during transfer
            RestoreClock(false);
        }

        public void StartHostSaveTransfer()
        {
            if (IsTransferring || CoopNetManager.Instance == null || !CoopNetManager.Instance.IsHost ||
                !CoopNetManager.Instance.IsConnected) return;
            if (!CanHost)
            {
                FailTransfer("Host colony is not ready.");
                return;
            }

            try
            {
                _transferId++;
                CaptureClock();
                IsTransferring = true;
                _transferDeadline = Time.realtimeSinceStartup + TRANSFER_TIMEOUT_SECONDS;
                StatusMessage = "Pausing world and generating snapshot...";

                // 1. Immediately pause the game world on Host (suppress SystemPatches duplicate packet)
                IsSuppressingPauseSync = true;
                try
                {
                    if (GameMgr.Instance != null && GameMgr.Instance._SysMgr != null)
                    {
                        GameMgr.Instance._SysMgr.SystemPause(true);
                    }
                    Time.timeScale = 0f;
                }
                finally
                {
                    IsSuppressingPauseSync = false;
                }


                Plugin.Log.LogInfo("[SaveTransferManager] World paused. Capturing current D_Data state in memory...");
                PlayDataMgr.Instance.Save();

                // 2. Serialize D_Data into an in-memory .zip archive without touching SaveFile/PlayFile or user AutoSaves!
                byte[]? zipBytes = SerializeGameDataToZipBytes(PlayDataMgr.Instance.m_GameData);
                if (zipBytes != null && zipBytes.Length > 0)
                {
                    SendSaveDataChunks(zipBytes);
                }
                else
                {
                    Plugin.Log.LogError("[SaveTransferManager] Failed to serialize D_Data into memory zip.");
                    FailTransfer("Could not serialize world snapshot.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SaveTransferManager] Error during save transfer: {ex}");
                FailTransfer("Could not send world snapshot.");
            }
        }

        private static byte[]? SerializeGameDataToZipBytes(D_Data gameData)
        {
            try
            {
                using (var memoryStream = new MemoryStream())
                {
                    using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        string cityName = string.IsNullOrEmpty(gameData.FileName) ? "CoopKingdom" : gameData.FileName;
                        var entry = archive.CreateEntry($"{cityName}_0_CoopSync.dat", System.IO.Compression.CompressionLevel.Optimal);
                        using (var entryStream = entry.Open())
                        {
                            var formatter = new BinaryFormatter();
                            formatter.Serialize(entryStream, gameData);
                        }
                    }
                    return memoryStream.ToArray();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SaveTransferManager] Exception in SerializeGameDataToZipBytes: {ex}");
                return null;
            }
        }

        private void SendSaveDataChunks(byte[] data)
        {
            int totalBytes = data.Length;
            int totalChunks = 1 + (totalBytes - 1) / CHUNK_SIZE;
            if (!ValidHeader(totalBytes, totalChunks)) { FailTransfer("World snapshot too large."); return; }

            Plugin.Log.LogInfo($"[SaveTransferManager] Sending world snapshot ({totalBytes} bytes in {totalChunks} chunks)...");

            // 1. Send Start packet
            NetDataWriter startWriter = new NetDataWriter();
            startWriter.Put(_transferId);
            startWriter.Put(totalBytes);
            startWriter.Put(totalChunks);
            CoopNetManager.Instance.SendPacket(PacketType.SaveTransferStart, startWriter, DeliveryMethod.ReliableOrdered);

            // 2. Send Chunks
            for (int i = 0; i < totalChunks; i++)
            {
                int offset = i * CHUNK_SIZE;
                int count = Mathf.Min(CHUNK_SIZE, totalBytes - offset);

                NetDataWriter chunkWriter = new NetDataWriter();
                chunkWriter.Put(_transferId);
                chunkWriter.Put(i);
                chunkWriter.Put(count);
                chunkWriter.Put(data, offset, count);

                CoopNetManager.Instance.SendPacket(PacketType.SaveTransferChunk, chunkWriter, DeliveryMethod.ReliableOrdered);
            }

            // 3. Send Complete packet
            NetDataWriter completeWriter = new NetDataWriter();
            completeWriter.Put(_transferId);
            CoopNetManager.Instance.SendPacket(PacketType.SaveTransferComplete, completeWriter, DeliveryMethod.ReliableOrdered);

            StatusMessage = "World snapshot sent. Waiting for Client to load...";
            Plugin.Log.LogInfo("[SaveTransferManager] World snapshot transfer completed. Waiting for ClientReady.");
        }

        private void HandlePacket(PacketType type, NetDataReader reader)
        {
            switch (type)
            {
                case PacketType.SaveTransferStart:
                {
                    if (!CoopNetManager.Instance.IsClient || reader.AvailableBytes != 12) return;
                    _transferId = reader.GetInt();
                    ClearPendingClientWorld();
                    _totalBytesExpected = reader.GetInt();
                    _totalChunksExpected = reader.GetInt();
                    if (!ValidHeader(_totalBytesExpected, _totalChunksExpected))
                    {
                        FailTransfer("Invalid world snapshot size.");
                        return;
                    }
                    CaptureClock();
                    _clientReceiveBuffer = new byte[_totalBytesExpected];
                    _chunksReceived = 0;
                    IsTransferring = true;
                    _transferDeadline = Time.realtimeSinceStartup + TRANSFER_TIMEOUT_SECONDS;
                    TransferProgress = 0f;
                    StatusMessage = $"Downloading world snapshot ({_totalBytesExpected / 1024} KB)...";
                    Plugin.Log.LogInfo($"[SaveTransferManager] Receiving save: {_totalBytesExpected} bytes in {_totalChunksExpected} chunks.");
                    break;
                }
                case PacketType.SaveTransferChunk:
                {
                    if (!CoopNetManager.Instance.IsClient || reader.AvailableBytes < 12 || reader.GetInt() != _transferId) return;
                    int chunkIndex = reader.GetInt();
                    int count = reader.GetInt();
                    if (_clientReceiveBuffer == null || !ValidChunk(_totalBytesExpected, _chunksReceived, chunkIndex, count, reader.AvailableBytes))
                    {
                        FailTransfer("World snapshot chunk is out of order or incomplete.");
                        return;
                    }
                    reader.GetBytes(_clientReceiveBuffer, chunkIndex * CHUNK_SIZE, count);
                    _chunksReceived++;
                    _transferDeadline = Time.realtimeSinceStartup + TRANSFER_TIMEOUT_SECONDS;
                    TransferProgress = (float)_chunksReceived / _totalChunksExpected;
                    StatusMessage = $"Downloading world: {(int)(TransferProgress * 100)}%";
                    break;
                }
                case PacketType.SaveTransferComplete:
                {
                    if (!CoopNetManager.Instance.IsClient || reader.AvailableBytes != 4 || reader.GetInt() != _transferId) return;
                    if (_clientReceiveBuffer == null || _chunksReceived != _totalChunksExpected)
                    {
                        FailTransfer("World snapshot is incomplete.");
                        return;
                    }

                    Plugin.Log.LogInfo("[SaveTransferManager] World snapshot received in full! Unpacking and loading...");
                    StatusMessage = "Loading world into game scene...";
                    ApplyDownloadedSave(_clientReceiveBuffer);
                    _clientReceiveBuffer = null;
                    // IsTransferring remains true until GameScene is loaded and WaitForSceneLoadedAndNotify finishes
                    break;
                }
                case PacketType.ClientReady:
                {
                    if (!CoopNetManager.Instance.IsHost || !IsTransferring ||
                        reader.AvailableBytes != 4 || reader.GetInt() != _transferId) return;
                    try
                    {
                        IsTransferring = false;
                        var queens = QueenSyncManager.Instance;
                        queens?.SetupQueens();
                        if (queens == null || queens.LocalCharacter == null || queens.RemoteCharacter == null)
                        {
                            FailTransfer("Host could not initialize queens.");
                            return;
                        }
                        CitizenSyncManager.Instance?.RefreshDetails();
                        WorldSyncManager.Instance?.ResetEnvironment();
                        WorldSyncManager.Instance?.SendWorldObjectBatch();
                        ItemSyncManager.Instance?.SendFullReconciliation();
                        RestoreClock(true);
                        StatusMessage = "World synchronized.";
                        ChatManager.Instance?.AddMessage("SYSTEM", "Player 2 joined!");
                    }
                    catch (Exception ex) { FailTransfer($"Host setup failed: {ex}"); }
                    break;
                }
            }
        }

        private void ApplyDownloadedSave(byte[] saveBytes)
        {
            string tempZipPath = Path.Combine(Path.GetTempPath(), $"Ratopia_Coop_Sync_{Process.GetCurrentProcess().Id}.zip");
            try
            {
                D_Data? loadedData = ExtractDataFromZipBytes(saveBytes);
                if (loadedData != null)
                {
                    File.WriteAllBytes(tempZipPath, saveBytes);
                    IsClientWorld = true;
                    PendingClientWorldData = loadedData;
                    PendingClientWorldPath = tempZipPath;

                    Plugin.Log.LogInfo($"[SaveTransferManager] D_Data deserialized from memory (File='{loadedData.FileName}', Dir='{loadedData.DirectoryName}', Day={loadedData.SystemData?.m_Day ?? -1})! Loading host world into PlayDataMgr...");

                    // Cancel any in-flight TitleUI/LoadMenuUI fades or background map coroutines before preparing host world state
                    MEC.Timing.KillCoroutines();
                    FadeMgr.Hide();

                    PlayDataMgr.Instance.BeforeLoad();
                    SaveLoadAsyncData.Dispose();
                    LedgerSheetManager.Dispose();
                    ActionLogManager.Dispose();
                    IndividualStatisticsManager.Dispose();
                    PlayTimeCounter.Deactivate();

                    SaveLoadAsyncData.Data = loadedData;
                    SaveLoadAsyncData.FilePath = tempZipPath;
                    SaveLoadAsyncData.Message = SaveLoadConfigure.TypeSaveLoadResult.Success;
                    SaveLoadAsyncData.IsFileLoading = false;

                    PlayDataMgr.Instance.LoadData(loadedData);
                    PlayDataMgr.Instance.LastDataFilePath = tempZipPath;
                    PlayDataMgr.Instance.m_SO_Data = null;
                    PlayDataMgr.Instance.IsSpaceOut = false;
                    PlayDataMgr.Instance.IsLoadGame = true;

                    int hostGameTime = loadedData.SystemData != null ? loadedData.SystemData.m_Day : 0;
                    Plugin.Log.LogInfo($"[SaveTransferManager] Transitioning to LoadingScene -> GameScene for Host world (Seed='{PlayDataMgr.Instance.StartSettingsData.Seed}', IsLoadGame={PlayDataMgr.Instance.IsLoadGame}, GameTime={hostGameTime}).");

                    // Trigger loading screen into GameScene under transition lock
                    IsApplyingCoopSceneTransition = true;
                    try
                    {
                        LoadingSceneMgr.LoadScene(SceneConfigure.SCENE_GAME, hostGameTime, false);
                    }
                    finally
                    {
                        IsApplyingCoopSceneTransition = false;
                    }

                    // Wait until scene is loaded and GameMgr + LoadMgr.LoadSettingC are completely ready, then notify host
                    StartCoroutine(WaitForSceneLoadedAndNotify(tempZipPath, _transferId));
                }
                else
                {
                    Plugin.Log.LogError("[SaveTransferManager] Failed to deserialize .dat from downloaded save bytes.");
                    FailTransfer("Invalid world snapshot.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SaveTransferManager] Error applying downloaded save: {ex}");
                FailTransfer("Could not load world snapshot.");
            }
        }

        private static D_Data? ExtractDataFromZipBytes(byte[] zipBytes)
        {
            try
            {
                using (var memoryStream = new MemoryStream(zipBytes))
                using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Read))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.FullName.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
                        {
                            Plugin.Log.LogInfo($"[SaveTransferManager] Found save entry: '{entry.FullName}' ({entry.Length} bytes). Deserializing...");
                            using (var stream = entry.Open())
                            {
                                var formatter = new BinaryFormatter();
                                return (D_Data)formatter.Deserialize(stream);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SaveTransferManager] Exception in ExtractDataFromZipBytes: {ex}");
            }
            return null;
        }

        private bool CurrentTransfer(int token) => IsTransferring && token == _transferId &&
            CoopNetManager.Instance != null && CoopNetManager.Instance.IsClientActive;

        private IEnumerator WaitForSceneLoadedAndNotify(string tempZipPath, int token)
        {
            // Wait using unscaled realtime (since Time.timeScale may be 0f during pause)
            // until GameScene is active AND MakeMapC + LoadMgr.LoadSettingC (PlayDataMgr.Instance.IsLoadGame) have 100% finished
            while (SceneManager.GetActiveScene().name != SceneConfigure.SCENE_GAME ||
                   GameMgr.Instance == null ||
                   GameMgr.Instance._T_UnitMgr == null ||
                   GameMgr.Instance._T_UnitMgr.m_Queen == null ||
                   GameMgr.Instance._TileMgr == null ||
                   GameMgr.Instance._TileMgr.m_MapLoading ||
                   GameMgr.Instance._TileMgr.m_GameLoading ||
                   GameMgr.Instance._TileMgr.m_MapInit ||
                   (PlayDataMgr.Instance != null && PlayDataMgr.Instance.IsLoadGame))
            {
                if (!CurrentTransfer(token)) yield break;
                yield return new WaitForSecondsRealtime(0.2f);
            }

            // Extra 0.3s realtime settle buffer after LoadSettingC finishes
            yield return new WaitForSecondsRealtime(0.3f);

            if (!CurrentTransfer(token)) yield break;
            try
            {
                if (File.Exists(tempZipPath))
                {
                    File.Delete(tempZipPath);
                }
            }
            catch
            {
                // Ignore temp file cleanup errors
            }

            if (!CurrentTransfer(token)) yield break;
            ClearPendingClientWorld();
            IsTransferring = false;
            try
            {
                var queens = QueenSyncManager.Instance;
                queens?.SetupQueens();
                if (queens == null || queens.LocalCharacter == null || queens.LocalCharacter != queens.Player2Worker ||
                    queens.RemoteCharacter == null)
                {
                    FailTransfer("Client could not initialize queens.");
                    yield break;
                }
                CitizenSyncManager.Instance?.MarkExistingUnitsAsPuppets();
                NetDataWriter readyWriter = new NetDataWriter();
                readyWriter.Put(token);
                CoopNetManager.Instance.SendPacket(PacketType.ClientReady, readyWriter, DeliveryMethod.ReliableOrdered);
                TransferProgress = 1f;
                StatusMessage = "World loaded.";
            }
            catch (Exception ex) { FailTransfer($"Client setup failed: {ex}"); }
        }

        private void OnDestroy()
        {
            if (CoopNetManager.Instance != null)
            {
                CoopNetManager.Instance.OnPacketReceivedEvent -= HandlePacket;
                CoopNetManager.Instance.OnConnectedEvent -= HandleConnected;
                CoopNetManager.Instance.OnDisconnectedEvent -= HandleDisconnected;
            }
        }
    }
}
