using System;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace RatopiaCoop.Network
{
    public class CoopNetManager : MonoBehaviour, INetEventListener
    {
        public static CoopNetManager Instance { get; private set; } = null!;

        public const int DEFAULT_PORT = 7777;
        public const string CONNECTION_KEY = "RatopiaCoop_" + Plugin.PLUGIN_VERSION;

        private LiteNetLib.NetManager? _netManager;
        private NetPeer? _serverPeer; // Set on Client
        private NetPeer? _clientPeer; // Set on Host

        public bool IsHost { get; private set; }
        public bool IsClient { get; private set; }
        public bool IsClientActive => IsClient && _serverPeer != null && _serverPeer.ConnectionState != ConnectionState.Disconnected;
        public bool IsConnected => IsHost ? (_clientPeer != null && _clientPeer.ConnectionState == ConnectionState.Connected) 
                                          : (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected);

        public int Ping => IsHost ? (_clientPeer?.Ping ?? 0) : (_serverPeer?.Ping ?? 0);
        public string StatusMessage { get; set; } = "Offline";

        // Callbacks
        public event Action? OnConnectedEvent;
        public event Action? OnDisconnectedEvent;
        public event Action<PacketType, NetDataReader>? OnPacketReceivedEvent;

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

        private void Update()
        {
            _netManager?.PollEvents();
            if (_pendingStop != null)
            {
                string reason = _pendingStop;
                Stop();
                StatusMessage = reason;
            }
        }

        public bool StartHost(int port = DEFAULT_PORT) => StartHost(port, false);

        public bool StartHost(int port, bool loopbackOnly)
        {
            if (!Sync.SaveTransferManager.CanHost)
            {
                StatusMessage = "Load a local colony before hosting.";
                return false;
            }
            if (port < 1 || port > 65535) { StatusMessage = "Invalid port"; return false; }
            Stop();

            _netManager = new LiteNetLib.NetManager(this)
            {
                AutoRecycle = true,
                ChannelsCount = 3,
                BroadcastReceiveEnabled = true,
                UnconnectedMessagesEnabled = true,
                IPv6Enabled = false
            };

            bool success = loopbackOnly
                ? _netManager.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, port)
                : _netManager.Start(port);
            if (success)
            {
                IsHost = true;
                IsClient = false;
                StatusMessage = $"Hosting on port {port}. Waiting for player...";
                Plugin.Log.LogInfo($"[CoopNetManager] Host started on port {port}");
            }
            else
            {
                StatusMessage = $"Failed to bind port {port}";
                Plugin.Log.LogError($"[CoopNetManager] Failed to start host on port {port}");
                Stop();
            }

            return success;
        }

        public bool Connect(string hostIp, int port = DEFAULT_PORT)
        {
            if (port < 1 || port > 65535) { StatusMessage = "Invalid port"; return false; }
            Stop();

            _netManager = new LiteNetLib.NetManager(this)
            {
                AutoRecycle = true,
                ChannelsCount = 3,
                IPv6Enabled = false
            };

            if (!_netManager.Start())
            {
                StatusMessage = "Failed to start network client";
                Plugin.Log.LogError("[CoopNetManager] Failed to start network client");
                Stop();
                return false;
            }

            IsHost = false;
            IsClient = true;
            StatusMessage = $"Connecting to {hostIp}:{port}...";
            Plugin.Log.LogInfo($"[CoopNetManager] Connecting to {hostIp}:{port}...");

            _serverPeer = _netManager.Connect(hostIp, port, CONNECTION_KEY);
            return _serverPeer != null;
        }

        private bool _sessionOpen;
        private string? _pendingStop;

        internal void AbortSession(string reason)
        {
            _pendingStop = reason; // Defer Stop until PollEvents has returned.
        }

        private void EndSession()
        {
            if (!_sessionOpen) return;
            _sessionOpen = false;
            if (OnDisconnectedEvent != null)
            {
                foreach (Action cleanup in OnDisconnectedEvent.GetInvocationList())
                {
                    try { cleanup(); }
                    catch (Exception ex) { Plugin.Log.LogError($"[CoopNetManager] Disconnect cleanup: {ex}"); }
                }
            }
            RatopiaCoop.Patches.SystemPatches.ResetPauseSyncCache();
        }

        public void Stop()
        {
            if (_netManager != null)
            {
                _netManager.Stop();
                _netManager = null;
            }

            _serverPeer = null;
            _clientPeer = null;
            EndSession();
            _pendingStop = null;
            IsHost = false;
            IsClient = false;
            StatusMessage = "Offline";

        }

        public void SendPacket(PacketType type, NetDataWriter writer, DeliveryMethod deliveryMethod = DeliveryMethod.ReliableOrdered)
        {
            if (writer == null) return;
            try
            {
                NetDataWriter finalWriter = new NetDataWriter();
                finalWriter.Put((byte)type);
                finalWriter.Put(writer.Data, 0, writer.Length);

                // If non-reliable delivery method exceeds single-packet MTU limit, promote to ReliableOrdered so LiteNetLib fragments it safely
                if (deliveryMethod != DeliveryMethod.ReliableOrdered && deliveryMethod != DeliveryMethod.ReliableUnordered)
                {
                    if (finalWriter.Length > 900)
                    {
                        deliveryMethod = DeliveryMethod.ReliableOrdered;
                    }
                }

                // Keep commands ordered together. Movement and unit heartbeats can advance independently.
                byte channel = type == PacketType.PlayerPosition ? (byte)1 :
                    type == PacketType.CitizenSync || type == PacketType.AnimalSync ||
                    type == PacketType.UnitPathCommit || type == PacketType.UnitAction ||
                    type == PacketType.UnitIdentitySync || type == PacketType.UnitDeathEvent ||
                    type == PacketType.AnimalDeath ? (byte)2 : (byte)0;
                if (IsHost)
                {
                    _clientPeer?.Send(finalWriter, channel, deliveryMethod);
                }
                else if (IsClient)
                {
                    _serverPeer?.Send(finalWriter, channel, deliveryMethod);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[CoopNetManager] Failed to send packet {type} ({writer.Length} bytes, {deliveryMethod}): {ex.Message}");
            }
        }

        // --- INetEventListener Callbacks ---

        public void OnConnectionRequest(ConnectionRequest request)
        {
            if (IsHost && _clientPeer == null)
            {
                string key = string.Empty;
                try
                {
                    if (request.Data.AvailableBytes > 0)
                    {
                        key = request.Data.PeekString();
                    }
                }
                catch { }

                if (key == CONNECTION_KEY)
                {
                    request.Accept();
                    Plugin.Log.LogInfo($"[CoopNetManager] Connection request accepted from {request.RemoteEndPoint}");
                }
                else
                {
                    NetDataWriter rejectWriter = new NetDataWriter();
                    rejectWriter.Put($"Mod version mismatch! Host={Plugin.PLUGIN_VERSION} ({CONNECTION_KEY}), ClientKey='{key}'. Install the exact same RatopiaCoop version on both PCs.");
                    request.Reject(rejectWriter);
                    Plugin.Log.LogWarning($"[CoopNetManager] Rejected {request.RemoteEndPoint} due to protocol/version mismatch (ClientKey='{key}', Expected='{CONNECTION_KEY}').");
                }
            }
            else
            {
                request.Reject();
                Plugin.Log.LogWarning($"[CoopNetManager] Connection request rejected from {request.RemoteEndPoint}");
            }
        }

        public void OnPeerConnected(NetPeer peer)
        {
            Plugin.Log.LogInfo($"[CoopNetManager] Peer connected: {peer}");
            if (IsHost)
            {
                _clientPeer = peer;
                StatusMessage = $"Player connected ({peer})";
            }
            else
            {
                _serverPeer = peer;
                StatusMessage = $"Connected to Host ({peer})";
            }

            _sessionOpen = true;
            OnConnectedEvent?.Invoke();
            RatopiaCoop.Patches.SystemPatches.ResetPauseSyncCache();
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            Plugin.Log.LogInfo($"[CoopNetManager] Peer disconnected: {peer}, reason: {disconnectInfo.Reason}");
            if (IsHost && _clientPeer == peer)
            {
                _clientPeer = null;
                StatusMessage = "Client disconnected. Waiting for player...";
            }
            else if (IsClient && _serverPeer == peer)
            {
                _serverPeer = null;
                string extraReason = string.Empty;
                try
                {
                    if (disconnectInfo.AdditionalData != null && disconnectInfo.AdditionalData.AvailableBytes > 0)
                    {
                        extraReason = disconnectInfo.AdditionalData.GetString();
                    }
                }
                catch { }
                StatusMessage = string.IsNullOrEmpty(extraReason)
                    ? $"Disconnected: {disconnectInfo.Reason}"
                    : extraReason;
                if (!string.IsNullOrEmpty(extraReason))
                {
                    Plugin.Log.LogWarning($"[CoopNetManager] Disconnect detail: {extraReason}");
                }
            }

            else return;
            EndSession();
            if (IsClient) IsClient = false;
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            if (!_sessionOpen || _pendingStop != null || peer != (IsHost ? _clientPeer : _serverPeer) || reader.AvailableBytes < 1) return;

            byte typeByte = reader.GetByte();
            PacketType type = (PacketType)typeByte;

            try { OnPacketReceivedEvent?.Invoke(type, reader); }
            catch (Exception ex) { Plugin.Log.LogError($"[CoopNetManager] Failed to apply {type}: {ex}"); }
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            Plugin.Log.LogError($"[CoopNetManager] Network error from {endPoint}: {socketError}");
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            // LAN Discovery responder
            if (IsHost && messageType == UnconnectedMessageType.Broadcast)
            {
                string msg = reader.GetString();
                if (msg == "RATOPIA_LAN_DISCOVER")
                {
                    NetDataWriter resp = new NetDataWriter();
                    resp.Put("RATOPIA_LAN_HOST");
                    resp.Put(Environment.MachineName);
                    _netManager?.SendUnconnectedMessage(resp, remoteEndPoint);
                }
            }
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

        private void OnDestroy()
        {
            Stop();
        }
    }
}
