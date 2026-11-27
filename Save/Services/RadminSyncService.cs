using NoSave.Services.Interfaces;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace NoSave.Services
{
    /// <summary>
    /// Sends the already chosen on/off state to other NoSave instances on the same Radmin VPN network.
    /// It does not decide when to block; MainPageVM still owns the firewall rule.
    /// </summary>
    public sealed class RadminSyncService : IRadminSyncService
    {
        public const int MaxPlayers = 4;

        private const int Port = 47821;
        private const int MaxRemotePlayers = MaxPlayers - 1;
        private const string Protocol = "NS1";
        private const string ConfigFileName = "sync.txt";
        private const string IdFileName = "sync.id";
        private const string SyncRuleName = "NoSave Sync";
        private const int SioUdpConnReset = -1744830452;

        private static readonly IPAddress RadminWideBroadcast = IPAddress.Parse("26.255.255.255");

        private readonly SyncSettings _settings;
        private readonly string _senderId;
        private readonly int _generation;
        private readonly object _gate = new object();
        private readonly object _sendLock = new object();
        private readonly Dictionary<string, PeerState> _seen = new Dictionary<string, PeerState>(StringComparer.Ordinal);
        private readonly List<TcpLink> _links = new List<TcpLink>();
        private readonly HashSet<IPAddress> _connecting = new HashSet<IPAddress>();

        private Timer _timer;
        private UdpClient _udp;
        private TcpListener _tcp;
        private Thread _receiveThread;
        private IPAddress _localAddress;
        private IPAddress _broadcast;
        private string _localAddressText = string.Empty;
        private string _configuredPeersText = string.Empty;
        private string _lastError = string.Empty;
        private string _transportStatus = string.Empty;
        private bool _listedOwnAddress;
        private bool _loggedNoAdapter;
        private int _loggedRx;
        private int _seq;
        private int _ticking;
        private bool _disposed;
        private bool _ruleEnsured;
        private int _announcedPlayers = -1;
        private bool _announcedBound;

        public event Action<bool> StateReceived;
        public event Action StatusChanged;

        private RadminSyncService(SyncSettings settings, string senderId, int generation)
        {
            _settings = settings;
            _senderId = senderId;
            _generation = generation;
        }

        public static RadminSyncService TryStart()
        {
            SyncSettings settings = SyncSettings.Load();
            if (settings == null)
                return null;

            string senderId;
            int generation;
            LoadIdentity(out senderId, out generation);

            RadminSyncService service = new RadminSyncService(settings, senderId, generation);
            service._timer = new Timer(service.OnTick, null, 400, 1000);
            return service;
        }

        public bool IsBound
        {
            get
            {
                lock (_gate)
                    return _udp != null;
            }
        }

        public int PlayerCount
        {
            get
            {
                lock (_gate)
                    return _udp == null ? 0 : _seen.Count + 1;
            }
        }

        public string LocalAddress
        {
            get
            {
                lock (_gate)
                    return _localAddressText;
            }
        }

        public string ConfiguredPeersText
        {
            get
            {
                lock (_gate)
                    return _configuredPeersText;
            }
        }

        public string LastError
        {
            get
            {
                lock (_gate)
                    return _lastError;
            }
        }

        public string TransportStatus
        {
            get
            {
                lock (_gate)
                    return _transportStatus;
            }
        }

        public bool ListedOwnAddress
        {
            get
            {
                lock (_gate)
                    return _listedOwnAddress;
            }
        }

        public void Publish(bool ruleActive)
        {
            if (_disposed)
                return;

            string text = BuildText("STATE", ruleActive ? "1" : "0");
            byte[] data = Encoding.UTF8.GetBytes(text);
            ThreadPool.QueueUserWorkItem(delegate
            {
                WriteTcp(text);
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    if (_disposed)
                        return;

                    Transmit(data, true);
                    WriteTcp(text);

                    if (attempt < 7)
                        Thread.Sleep(100);
                }
            });
        }

        public void Dispose()
        {
            UdpClient client;
            TcpListener tcp;
            List<TcpLink> links;
            Thread thread;

            lock (_sendLock)
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;

                    _disposed = true;
                    client = _udp;
                    _udp = null;
                    tcp = _tcp;
                    _tcp = null;
                    links = new List<TcpLink>(_links);
                    _links.Clear();
                    thread = _receiveThread;
                    _receiveThread = null;
                }
            }

            if (_timer != null)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                _timer.Dispose();
            }

            if (tcp != null)
            {
                try
                {
                    tcp.Stop();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("NoSave sync close failed: " + ex.Message);
                }
            }

            foreach (TcpLink link in links)
            {
                try
                {
                    link.Client.Close();
                }
                catch (Exception)
                {
                }
            }

            if (client != null)
            {
                try
                {
                    client.Close();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("NoSave sync close failed: " + ex.Message);
                }
            }

            if (thread != null && thread.IsAlive)
                thread.Join(1000);

            RemoveInboundRule();
        }

        private void OnTick(object state)
        {
            if (_disposed)
                return;

            if (Interlocked.Exchange(ref _ticking, 1) == 1)
                return;

            try
            {
                if (!TryBind())
                {
                    AnnounceIfChanged();
                    return;
                }

                TouchLinkedPeers();
                ExpirePeers();
                EnsureInboundRule();
                string hello = BuildText("HELLO", "1");
                Transmit(Encoding.UTF8.GetBytes(hello), false);
                WriteTcp(hello);
                ProbePeers();
                AnnounceIfChanged();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("NoSave sync tick failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _ticking, 0);
            }
        }

        private bool TryBind()
        {
            lock (_gate)
            {
                if (_disposed || _udp != null)
                    return _udp != null;
            }

            AdapterInfo adapter = FindRadminAdapter();
            if (adapter == null)
            {
                if (!_loggedNoAdapter)
                {
                    _loggedNoAdapter = true;
                    Log("Radmin adapter not found");
                }

                return false;
            }

            bool listedOwnAddress = false;
            foreach (IPAddress peer in _settings.Peers)
            {
                if (peer.Equals(adapter.Address))
                    listedOwnAddress = true;
            }

            _settings.RemovePeer(adapter.Address);
            string peersText = FormatPeers(_settings.Peers);
            lock (_gate)
            {
                _localAddressText = adapter.Address.ToString();
                _configuredPeersText = peersText;
                _listedOwnAddress = listedOwnAddress && _settings.Peers.Count == 0;
            }

            EnsureInboundRule();

            UdpClient client = null;
            try
            {
                client = new UdpClient(AddressFamily.InterNetwork);
                try
                {
                    client.EnableBroadcast = true;
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    client.Client.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
                }
                catch (Exception optionError)
                {
                    Log("socket option: " + optionError.Message);
                }

                client.Client.Bind(new IPEndPoint(IPAddress.Any, Port));

                Thread thread = new Thread(ReceiveLoop);
                thread.IsBackground = true;
                thread.Name = "NoSave.Sync";

                lock (_gate)
                {
                    if (_disposed)
                    {
                        client.Close();
                        return false;
                    }

                    _udp = client;
                    _localAddress = adapter.Address;
                    _broadcast = adapter.Broadcast;
                    _localAddressText = adapter.Address.ToString();
                    _receiveThread = thread;
                    thread.Start();
                }

                Log("listening " + adapter.Address + ":" + Port + " wait=" + peersText);
                StartTcp();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    MakeAdapterPrivate(adapter.Address);
                });
                return true;
            }
            catch (Exception ex)
            {
                lock (_gate)
                    _lastError = ex.Message;
                Log("bind failed: " + ex.Message);
                if (client != null)
                    client.Close();
                return false;
            }
        }

        private void ReceiveLoop()
        {
            while (!_disposed)
            {
                UdpClient client;
                lock (_gate)
                    client = _udp;

                if (client == null)
                    return;

                try
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = client.Receive(ref remote);
                    if (data != null && remote != null)
                        HandlePacket(data, remote);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    if (_disposed)
                        return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("NoSave sync receive failed: " + ex.Message);
                    if (_disposed)
                        return;
                }
            }
        }

        private void HandlePacket(byte[] data, IPEndPoint remote)
        {
            if (data.Length == 0 || data.Length > 256)
                return;

            if (_localAddress != null && remote.Address.Equals(_localAddress))
                return;

            string text;
            try
            {
                text = Encoding.UTF8.GetString(data).Trim().TrimStart('\uFEFF');
            }
            catch (Exception)
            {
                return;
            }

            int marker = text.IndexOf(Protocol + "|", StringComparison.Ordinal);
            if (marker > 0)
                text = text.Substring(marker);

            string[] parts = text.Split('|');
            if (parts.Length != 7 || parts[0] != Protocol)
                return;

            if (!string.Equals(parts[1], _settings.Room, StringComparison.Ordinal))
                return;

            string senderId = parts[2];
            if (!IsToken(senderId) || string.Equals(senderId, _senderId, StringComparison.OrdinalIgnoreCase))
                return;

            int generation;
            int seq;
            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation) || generation <= 0)
                return;
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out seq) || seq <= 0)
                return;

            string type = parts[5];
            string payload = parts[6];
            if (type != "HELLO" && type != "STATE")
                return;

            bool apply = false;
            bool enabled = false;
            bool membershipChanged = false;

            lock (_gate)
            {
                if (_disposed)
                    return;

                if (_localAddress != null && remote.Address.Equals(_localAddress))
                    return;

                int playersBefore = _seen.Count;
                PeerState peer;
                if (!TryTrack(senderId, generation, remote.Address, out peer) || peer == null)
                    return;

                membershipChanged = _seen.Count != playersBefore;

                if (type == "STATE")
                {
                    if (payload != "0" && payload != "1")
                        return;

                    enabled = payload == "1";
                    if (!peer.HasStateSeq || seq > peer.LastStateSeq)
                    {
                        peer.HasStateSeq = true;
                        peer.LastStateSeq = seq;
                        apply = true;
                    }
                }
            }

            if (membershipChanged)
                AnnounceIfChanged();

            if (apply)
            {
                Action<bool> handler = StateReceived;
                if (handler != null)
                    handler(enabled);
            }
        }

        private bool TryTrack(string senderId, int generation, IPAddress address, out PeerState peer)
        {
            string previousId = FindIdByAddress(address);
            if (previousId != null && !string.Equals(previousId, senderId, StringComparison.OrdinalIgnoreCase))
                _seen.Remove(previousId);

            PeerState existing;
            if (_seen.TryGetValue(senderId, out existing))
            {
                if (generation < existing.Generation)
                {
                    peer = null;
                    return false;
                }

                if (generation > existing.Generation)
                {
                    existing.Generation = generation;
                    existing.HasStateSeq = false;
                }

                existing.EndPoint = new IPEndPoint(address, Port);
                existing.LastSeenUtc = DateTime.UtcNow;
                peer = existing;
                return true;
            }

            if (_seen.Count >= MaxRemotePlayers)
            {
                peer = null;
                return false;
            }

            PeerState created = new PeerState();
            created.EndPoint = new IPEndPoint(address, Port);
            created.LastSeenUtc = DateTime.UtcNow;
            created.Generation = generation;
            _seen[senderId] = created;
            peer = created;
            return true;
        }

        private string FindIdByAddress(IPAddress address)
        {
            foreach (KeyValuePair<string, PeerState> pair in _seen)
            {
                if (pair.Value.EndPoint.Address.Equals(address))
                    return pair.Key;
            }

            return null;
        }

        private void StartTcp()
        {
            try
            {
                TcpListener listener = new TcpListener(IPAddress.Any, Port);
                listener.Start();

                lock (_gate)
                {
                    if (_disposed)
                    {
                        listener.Stop();
                        return;
                    }

                    _tcp = listener;
                }

                Thread thread = new Thread(AcceptLoop);
                thread.IsBackground = true;
                thread.Name = "NoSave.SyncTcp";
                thread.Start();
            }
            catch (Exception ex)
            {
                Log("tcp listen failed: " + ex.Message);
            }
        }

        private void AcceptLoop()
        {
            while (!_disposed)
            {
                TcpListener listener;
                lock (_gate)
                    listener = _tcp;

                if (listener == null)
                    return;

                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    TrackLink(client);
                }
                catch (SocketException)
                {
                    if (_disposed)
                        return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log("tcp accept failed: " + ex.Message);
                    if (_disposed)
                        return;
                }
            }
        }

        private void ProbePeers()
        {
            List<IPAddress> pending = new List<IPAddress>();
            lock (_gate)
            {
                foreach (IPAddress peer in _settings.Peers)
                {
                    if (HasLink(peer) || _connecting.Contains(peer))
                        continue;

                    _connecting.Add(peer);
                    pending.Add(peer);
                }
            }

            foreach (IPAddress peer in pending)
                ThreadPool.QueueUserWorkItem(ConnectPeer, peer);
        }

        private void ConnectPeer(object state)
        {
            IPAddress peer = (IPAddress)state;
            TcpClient client = new TcpClient();
            client.NoDelay = true;
            try
            {
                IAsyncResult result = client.BeginConnect(peer, Port, null, null);
                if (!result.AsyncWaitHandle.WaitOne(1200))
                {
                    client.Close();
                    SetTransport(DescribeProbe(peer, ProbePing(peer), true));
                    return;
                }

                client.EndConnect(result);
                NoteConnectedPeer(peer);
                SetTransport(peer + ": канал открыт");
                TrackLink(client);
            }
            catch (SocketException ex)
            {
                bool refused = ex.SocketErrorCode == SocketError.ConnectionRefused;
                SetTransport(DescribeProbe(peer, ProbePing(peer), !refused));
                Log("tcp " + peer + " " + ex.SocketErrorCode);
                client.Close();
            }
            catch (Exception ex)
            {
                SetTransport(peer + ": " + ex.Message);
                Log("tcp " + peer + " " + ex.Message);
                client.Close();
            }
            finally
            {
                lock (_gate)
                    _connecting.Remove(peer);
            }
        }

        private static string ProbePing(IPAddress peer)
        {
            try
            {
                using (Ping ping = new Ping())
                {
                    PingReply reply = ping.Send(peer, 800);
                    if (reply != null && reply.Status == IPStatus.Success)
                        return "ping " + reply.RoundtripTime.ToString(CultureInfo.InvariantCulture) + " ms";

                    return "ping нет";
                }
            }
            catch (Exception)
            {
                return "ping нет";
            }
        }

        private static string DescribeProbe(IPAddress peer, string pingText, bool silent)
        {
            bool pingOk = pingText.IndexOf("ms", StringComparison.Ordinal) >= 0;
            if (!pingOk)
                return peer + ": в Radmin не отвечает. Сверьте этот адрес в окне Radmin VPN.";

            if (silent)
                return peer + ": " + pingText + ". Компьютер виден, но Windows на том ПК не пускает NoSave.";

            return peer + ": " + pingText + ". На том ПК не запущена эта сборка NoSave.";
        }

        private void TrackLink(TcpClient client)
        {
            IPEndPoint remote = client.Client.RemoteEndPoint as IPEndPoint;
            if (remote == null)
            {
                client.Close();
                return;
            }

            client.NoDelay = true;
            TcpLink link = new TcpLink();
            link.Client = client;
            link.Address = remote.Address;
            link.Stream = client.GetStream();

            lock (_gate)
            {
                if (_disposed)
                {
                    client.Close();
                    return;
                }

                _links.Add(link);
            }

            NoteConnectedPeer(link.Address);
            ThreadPool.QueueUserWorkItem(delegate
            {
                ReadLink(link);
            });
            SendLine(link, BuildText("HELLO", "1"));
        }

        private void ReadLink(TcpLink link)
        {
            try
            {
                byte[] buffer = new byte[512];
                StringBuilder line = new StringBuilder();
                while (!_disposed)
                {
                    int read = link.Stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        break;

                    string chunk = Encoding.UTF8.GetString(buffer, 0, read);
                    for (int i = 0; i < chunk.Length; i++)
                    {
                        char c = chunk[i];
                        if (c != '\n')
                        {
                            line.Append(c);
                            continue;
                        }

                        string text = line.ToString().Trim().TrimStart('\uFEFF');
                        line.Clear();
                        if (text.Length == 0)
                            continue;

                        if (_loggedRx < 3)
                        {
                            _loggedRx++;
                            Log("rx " + link.Address + " " + text);
                        }

                        HandlePacket(Encoding.UTF8.GetBytes(text), new IPEndPoint(link.Address, Port));
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    Log("tcp read failed: " + ex.Message);
            }
            finally
            {
                lock (_gate)
                    _links.Remove(link);

                ForgetPeer(link.Address);

                try
                {
                    link.Client.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        private void WriteTcp(string text)
        {
            TcpLink[] links;
            lock (_gate)
                links = _links.ToArray();

            foreach (TcpLink link in links)
                SendLine(link, text);
        }

        private void SendLine(TcpLink link, string text)
        {
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(text + "\n");
                link.Stream.Write(data, 0, data.Length);
                link.Stream.Flush();
            }
            catch (Exception ex)
            {
                Log("tcp send failed: " + ex.Message);
                try
                {
                    link.Client.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        private void NoteConnectedPeer(IPAddress address)
        {
            bool changed = false;
            lock (_gate)
            {
                if (FindIdByAddress(address) != null || _seen.Count >= MaxRemotePlayers)
                    return;

                PeerState peer = new PeerState();
                peer.EndPoint = new IPEndPoint(address, Port);
                peer.LastSeenUtc = DateTime.UtcNow;
                peer.Generation = 1;
                _seen["link" + address] = peer;
                changed = true;
            }

            if (changed)
                AnnounceIfChanged();
        }

        private void TouchLinkedPeers()
        {
            lock (_gate)
            {
                foreach (TcpLink link in _links)
                {
                    if (!link.Client.Connected)
                        continue;

                    string id = FindIdByAddress(link.Address);
                    if (id == null)
                        continue;

                    _seen[id].LastSeenUtc = DateTime.UtcNow;
                }
            }
        }

        private void ForgetPeer(IPAddress address)
        {
            bool changed = false;
            lock (_gate)
            {
                foreach (TcpLink link in _links)
                {
                    if (link.Address.Equals(address) && link.Client.Connected)
                        return;
                }

                string id = FindIdByAddress(address);
                if (id == null)
                    return;

                _seen.Remove(id);
                changed = true;
            }

            if (changed)
                AnnounceIfChanged();
        }

        private bool HasLink(IPAddress address)
        {
            foreach (TcpLink link in _links)
            {
                if (link.Address.Equals(address) && link.Client.Connected)
                    return true;
            }

            return false;
        }

        private void SetTransport(string status)
        {
            lock (_gate)
                _transportStatus = status;

            Log(status);
            AnnounceIfChanged();
        }

        private static void MakeAdapterPrivate(IPAddress address)
        {
            try
            {
                string command = "Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -eq '"
                    + address
                    + "' } | ForEach-Object { Set-NetConnectionProfile -InterfaceIndex $_.InterfaceIndex -NetworkCategory Private }";
                ProcessStartInfo info = new ProcessStartInfo();
                info.FileName = "powershell.exe";
                info.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + command + "\"";
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                using (Process process = Process.Start(info))
                {
                    if (process != null)
                        process.WaitForExit(8000);
                }
            }
            catch (Exception ex)
            {
                Log("private profile failed: " + ex.Message);
            }
        }

        private void ExpirePeers()
        {
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-4);
            lock (_gate)
            {
                List<string> stale = new List<string>();
                foreach (KeyValuePair<string, PeerState> pair in _seen)
                {
                    if (pair.Value.LastSeenUtc < cutoff)
                        stale.Add(pair.Key);
                }

                foreach (string id in stale)
                    _seen.Remove(id);
            }
        }

        private string BuildText(string type, string payload)
        {
            int seq;
            lock (_gate)
                seq = ++_seq;

            string message = Protocol
                + "|" + _settings.Room
                + "|" + _senderId
                + "|" + _generation.ToString(CultureInfo.InvariantCulture)
                + "|" + seq.ToString(CultureInfo.InvariantCulture)
                + "|" + type
                + "|" + payload;

            return message;
        }

        private void Transmit(byte[] data, bool statePacket)
        {
            List<IPEndPoint> targets = new List<IPEndPoint>();
            IPAddress broadcast = null;
            IPAddress local = null;
            bool sendBroadcast = false;

            lock (_gate)
            {
                if (_udp == null || _disposed)
                    return;

                foreach (IPAddress peer in _settings.Peers)
                    targets.Add(new IPEndPoint(peer, Port));

                foreach (KeyValuePair<string, PeerState> pair in _seen)
                {
                    IPAddress address = pair.Value.EndPoint.Address;
                    bool alreadyListed = false;
                    foreach (IPEndPoint target in targets)
                    {
                        if (target.Address.Equals(address))
                        {
                            alreadyListed = true;
                            break;
                        }
                    }

                    if (!alreadyListed)
                        targets.Add(pair.Value.EndPoint);
                }

                broadcast = _broadcast;
                local = _localAddress;
                sendBroadcast = true;
            }

            foreach (IPEndPoint target in targets)
                SendDatagram(data, target);

            if (!sendBroadcast || broadcast == null)
                return;

            SendDatagram(data, new IPEndPoint(broadcast, Port));

            if (local != null
                && local.GetAddressBytes()[0] == 26
                && !broadcast.Equals(RadminWideBroadcast))
            {
                SendDatagram(data, new IPEndPoint(RadminWideBroadcast, Port));
            }
        }

        private void SendDatagram(byte[] data, IPEndPoint target)
        {
            lock (_sendLock)
            {
                UdpClient client;
                lock (_gate)
                    client = _udp;

                if (client == null || _disposed)
                    return;

                try
                {
                    client.Send(data, data.Length, target);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("NoSave sync send failed: " + ex.Message);
                }
            }
        }

        private void AnnounceIfChanged()
        {
            bool changed = false;

            lock (_gate)
            {
                bool bound = _udp != null;
                int players = bound ? _seen.Count + 1 : 0;
                if (players != _announcedPlayers || bound != _announcedBound)
                {
                    _announcedPlayers = players;
                    _announcedBound = bound;
                    changed = true;
                }
            }

            if (!changed)
                return;

            Action handler = StatusChanged;
            if (handler != null)
                handler();
        }

        private static AdapterInfo FindRadminAdapter()
        {
            NetworkInterface[] nics;
            try
            {
                nics = NetworkInterface.GetAllNetworkInterfaces();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("NoSave sync adapter lookup failed: " + ex.Message);
                return null;
            }

            AdapterInfo fallback = null;
            foreach (NetworkInterface nic in nics)
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                bool nameMatch = ContainsRadmin(nic.Name) || ContainsRadmin(nic.Description);

                IPInterfaceProperties properties;
                try
                {
                    properties = nic.GetIPProperties();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("NoSave sync adapter properties failed: " + ex.Message);
                    continue;
                }

                foreach (UnicastIPAddressInformation address in properties.UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    byte[] bytes = address.Address.GetAddressBytes();
                    bool radminRange = bytes.Length == 4 && bytes[0] == 26;
                    if (!nameMatch && !radminRange)
                        continue;

                    AdapterInfo info = new AdapterInfo();
                    info.Address = address.Address;
                    info.Broadcast = GetBroadcast(address);
                    if (nameMatch && radminRange)
                        return info;

                    if (fallback == null)
                        fallback = info;
                }
            }

            return fallback;
        }

        private static IPAddress GetBroadcast(UnicastIPAddressInformation address)
        {
            byte[] ip = address.Address.GetAddressBytes();
            byte[] mask = address.IPv4Mask == null ? null : address.IPv4Mask.GetAddressBytes();
            if (mask == null || mask.Length != 4 || (mask[0] == 0 && mask[1] == 0 && mask[2] == 0 && mask[3] == 0))
                mask = new byte[] { 255, 0, 0, 0 };

            byte[] broadcast = new byte[4];
            for (int i = 0; i < 4; i++)
                broadcast[i] = (byte)(ip[i] | (mask[i] ^ 255));

            return new IPAddress(broadcast);
        }

        private static bool ContainsRadmin(string value)
        {
            return !string.IsNullOrEmpty(value)
                && value.IndexOf("Radmin", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void EnsureInboundRule()
        {
            if (_ruleEnsured)
                return;

            try
            {
                RunNetsh("advfirewall firewall delete rule name=\"NoSave Sync\"");
                RunNetsh("advfirewall firewall delete rule name=\"NoSave Sync TCP\"");
                int udp = RunNetsh(
                    "advfirewall firewall add rule name=\"NoSave Sync\" dir=in action=allow protocol=UDP localport="
                    + Port.ToString(CultureInfo.InvariantCulture)
                    + " profile=any enable=yes");
                int tcp = RunNetsh(
                    "advfirewall firewall add rule name=\"NoSave Sync TCP\" dir=in action=allow protocol=TCP localport="
                    + Port.ToString(CultureInfo.InvariantCulture)
                    + " profile=any enable=yes");

                _ruleEnsured = udp == 0 && tcp == 0;
                Log("firewall udp " + udp + " tcp " + tcp);
            }
            catch (Exception ex)
            {
                Log("firewall rule failed: " + ex.Message);
            }
        }

        private static void RemoveInboundRule()
        {
            try
            {
                RunNetsh("advfirewall firewall delete rule name=\"NoSave Sync\"");
                RunNetsh("advfirewall firewall delete rule name=\"NoSave Sync TCP\"");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("NoSave sync firewall rule remove failed: " + ex.Message);
            }
        }

        private static int RunNetsh(string arguments)
        {
            ProcessStartInfo info = new ProcessStartInfo();
            info.FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe");
            info.Arguments = arguments;
            info.UseShellExecute = false;
            info.CreateNoWindow = true;

            using (Process process = Process.Start(info))
            {
                if (process == null)
                    return -1;
                if (!process.WaitForExit(8000))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception)
                    {
                    }

                    return -1;
                }

                return process.ExitCode;
            }
        }

        private static void Log(string message)
        {
            Debug.WriteLine("NoSave sync: " + message);
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sync.log");
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss ") + message + Environment.NewLine);
            }
            catch (Exception)
            {
            }
        }

        private static string FormatPeers(List<IPAddress> peers)
        {
            if (peers.Count == 0)
                return string.Empty;

            string[] items = new string[peers.Count];
            for (int i = 0; i < peers.Count; i++)
                items[i] = peers[i].ToString();

            return string.Join(", ", items);
        }

        private static void LoadIdentity(out string senderId, out int generation)
        {
            senderId = NewToken();
            generation = 1;

            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, IdFileName);
            try
            {
                if (File.Exists(path))
                {
                    string[] parts = File.ReadAllText(path).Trim().Split(':');
                    int current;
                    if (parts.Length == 2
                        && IsToken(parts[0])
                        && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out current)
                        && current > 0
                        && current < int.MaxValue - 1)
                    {
                        senderId = parts[0].ToLowerInvariant();
                        generation = current + 1;
                    }
                }

                File.WriteAllText(path, senderId + ":" + generation.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("NoSave sync identity failed: " + ex.Message);
            }
        }

        private static string NewToken()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        private static bool IsToken(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length != 8)
                return false;

            foreach (char c in value)
            {
                bool hex = (c >= '0' && c <= '9')
                    || (c >= 'a' && c <= 'f')
                    || (c >= 'A' && c <= 'F');
                if (!hex)
                    return false;
            }

            return true;
        }

        private sealed class TcpLink
        {
            public TcpClient Client;
            public IPAddress Address;
            public NetworkStream Stream;
        }

        private sealed class PeerState
        {
            public IPEndPoint EndPoint;
            public DateTime LastSeenUtc;
            public int Generation;
            public int LastStateSeq;
            public bool HasStateSeq;
        }

        private sealed class AdapterInfo
        {
            public IPAddress Address;
            public IPAddress Broadcast;
        }

        private sealed class SyncSettings
        {
            public string Room;
            public readonly List<IPAddress> Peers = new List<IPAddress>();

            public void RemovePeer(IPAddress address)
            {
                for (int i = Peers.Count - 1; i >= 0; i--)
                {
                    if (Peers[i].Equals(address))
                        Peers.RemoveAt(i);
                }
            }

            public static SyncSettings Load()
            {
                string path = FindConfigPath();
                if (path == null)
                    return null;

                string room = null;
                List<IPAddress> peers = new List<IPAddress>();

                string[] lines;
                try
                {
                    lines = ReadConfigLines(path);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("NoSave sync config failed: " + ex.Message);
                    return null;
                }

                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                        continue;

                    int separator = line.IndexOf('=');
                    if (separator <= 0)
                        continue;

                    string key = line.Substring(0, separator).Trim();
                    string value = line.Substring(separator + 1).Trim().Trim('"');
                    if (key.Equals("room", StringComparison.OrdinalIgnoreCase))
                    {
                        room = value;
                    }
                    else if (key.Equals("peer", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("peers", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] items = value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (string item in items)
                            AddPeer(peers, item.Trim());
                    }
                }

                if (string.IsNullOrWhiteSpace(room) || room.Length > 32 || room.IndexOf('|') >= 0)
                    return null;

                SyncSettings settings = new SyncSettings();
                settings.Room = room;
                int limit = Math.Min(peers.Count, MaxRemotePlayers);
                for (int i = 0; i < limit; i++)
                    settings.Peers.Add(peers[i]);

                return settings;
            }

            private static string FindConfigPath()
            {
                string directory = AppDomain.CurrentDomain.BaseDirectory;
                string primary = Path.Combine(directory, ConfigFileName);
                if (File.Exists(primary))
                    return primary;

                string alternate = Path.Combine(directory, ConfigFileName + ".txt");
                if (File.Exists(alternate))
                    return alternate;

                return null;
            }

            private static string[] ReadConfigLines(string path)
            {
                byte[] bytes = File.ReadAllBytes(path);
                string text;
                if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                    text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
                else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                    text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
                else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                    text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                else
                    text = Encoding.UTF8.GetString(bytes);

                return text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            }

            private static void AddPeer(List<IPAddress> peers, string text)
            {
                if (peers.Count >= MaxRemotePlayers)
                    return;

                IPAddress address;
                if (!IPAddress.TryParse(text, out address) || address.AddressFamily != AddressFamily.InterNetwork)
                    return;

                foreach (IPAddress existing in peers)
                {
                    if (existing.Equals(address))
                        return;
                }

                peers.Add(address);
            }
        }
    }
}
