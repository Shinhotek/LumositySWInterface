using System;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Common.Sock
{
    internal class ClientSocket
    {
        internal class StateObject
        {
            // Client  socket.
            public Socket workSocket = null;
            // Size of receive buffer.
            public const int BufferSize = 52428800;
            // Receive buffer.
            public byte[] buffer = new byte[BufferSize];
            // Received data string.
            public StringBuilder sb = new StringBuilder();
            // 수신 조각 경계에서 멀티바이트 문자가 잘려도 깨지지 않도록 상태를 유지하는 Decoder
            public Decoder decoder = null;
        }

        public enum ClientStatus { None, Connecting, Conected, }

        Socket _client = null;

        string _strDnsname = "127.0.0.1";
        int _nPort = 5555;
        BackgroundWorker _bgwConnecting = new BackgroundWorker();
        int _nConnectTimeout = 7000;
        volatile ClientStatus _enStatus = ClientStatus.None;

        // ManualResetEvent instances signal completion. (인스턴스마다 따로 가진다)
        private readonly ManualResetEvent connectDone = new ManualResetEvent(false);

        public delegate void DataReceiveHandler(Socket handler, string data);
        public delegate void DisconnectedHandler(Socket handler);

        public event DataReceiveHandler dataReceiveEvent;
        public event DisconnectedHandler disconnectedEvent;

        string _strParseContentStart = "";
        string _strParseContentEnd = "<EOF>";

        string _strEncoding = "EUC-KR";


        public string ParseContentStart
        {
            get { return _strParseContentStart; }
            set { _strParseContentStart = value; }
        }

        public string ParseContentEnd
        {
            get { return _strParseContentEnd; }
            set { _strParseContentEnd = value; }
        }

        public ClientStatus CommStatus
        {
            get { return _enStatus; }
        }

        public string EncodingType
        {
            get { return _strEncoding; }
            set { _strEncoding = value; }
        }


        public ClientSocket()
        {
            _bgwConnecting.WorkerSupportsCancellation = true;
            _bgwConnecting.DoWork += Connect;
        }

        public bool IsConnected
        {
            get
            {
                Socket client = _client;
                if (client != null)
                {
                    try
                    {
                        return client.Connected;
                    }
                    catch (ObjectDisposedException)
                    {
                        return false;
                    }
                }

                return false;
            }
        }

        public void StartConnect(string dnsname, int port, DataReceiveHandler func, int timeOut = 7000)
        {
            if (!_bgwConnecting.IsBusy)
            {
                // 재연결할 때 같은 핸들러가 중복 구독되지 않도록 먼저 뺀 뒤 추가한다.
                dataReceiveEvent -= func;
                dataReceiveEvent += func;
                _strDnsname = dnsname;
                _nPort = port;
                _nConnectTimeout = timeOut;
                // 연결 시도가 끝날 때까지 Connecting 으로 둔다. 호출자는 이 상태가 바뀌면 시도가 끝난 것으로 본다.
                // (작업 스레드가 시작되기 전 None 구간 때문에 바로 실패로 오판하지 않도록 여기서 먼저 설정)
                _enStatus = ClientStatus.Connecting;
                _bgwConnecting.RunWorkerAsync();
            }
        }

        public void Disconnect()
        {
            connectDone.Set();
            _bgwConnecting.CancelAsync();

            // _client 를 먼저 비워 두면 이후 수신 콜백에서 끊김 이벤트를 다시 발생시키지 않는다.
            Socket client = Interlocked.Exchange(ref _client, null);
            CloseSocket(client);

            _enStatus = ClientStatus.None;
        }

        private static void CloseSocket(Socket client)
        {
            if (client == null)
            {
                return;
            }

            try
            {
                if (client.Connected)
                {
                    client.Shutdown(SocketShutdown.Both);
                }
            }
            catch (Exception)
            {
            }

            try
            {
                client.Close();
            }
            catch (Exception)
            {
            }
        }

        private void RaiseConnectFailed(Socket client)
        {
            DataReceiveHandler handler = dataReceiveEvent;
            if (handler != null)
            {
                try
                {
                    handler(client, "Connected Failed");
                }
                catch (Exception E)
                {
                    Console.WriteLine(E.ToString());
                }
            }
        }

        private void Connect(object sender, DoWorkEventArgs e)
        {
            connectDone.Reset();

            Socket client = null;
            try
            {
                IPAddress ipAddress;
                if (!IPAddress.TryParse(_strDnsname, out ipAddress))
                {
                    // 잘못된 IP 주소 형식: 예외로 BackgroundWorker 가 끝나지 않게 실패로 보고한다.
                    _enStatus = ClientStatus.None;
                    RaiseConnectFailed(null);
                    return;
                }

                IPEndPoint remoteEP = new IPEndPoint(ipAddress, _nPort);

                // Create a TCP/IP socket.
                client = new Socket(ipAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                LimitSynRetransmissions(client);
                _client = client;

                // Connect to the remote endpoint.
                _enStatus = ClientStatus.Connecting;
                client.BeginConnect(remoteEP, new AsyncCallback(ConnectCallback), client);
                connectDone.WaitOne(_nConnectTimeout);

                if (_client != client)
                {
                    // 연결 대기 중에 Disconnect() 가 불렸다.
                    CloseSocket(client);
                    return;
                }

                if (!client.Connected)
                {
                    Interlocked.CompareExchange(ref _client, null, client);
                    CloseSocket(client);
                    _enStatus = ClientStatus.None;
                    RaiseConnectFailed(client);
                }
                else
                {
                    _enStatus = ClientStatus.Conected;
                    Receive(client);
                }
            }
            catch (Exception E)
            {
                Console.WriteLine(E.ToString());

                if (client != null)
                {
                    Interlocked.CompareExchange(ref _client, null, client);
                    CloseSocket(client);
                }
                _enStatus = ClientStatus.None;
                RaiseConnectFailed(client);
            }
            finally
            {
                connectDone.Reset();
            }
        }

        // WSAIoctl SIO_TCP_INITIAL_RTO (Windows 8 / Server 2012 이상)
        private const int SIO_TCP_INITIAL_RTO = unchecked((int)0x98000011);

        /// <summary>
        /// Windows 는 연결이 거부(RST)돼도 500ms 간격으로 SYN 을 다시 보내 기본 약 2초 뒤에야 실패를 알린다.
        /// SYN 재전송을 1회로 줄여 Lumosity 가 꺼져 있을 때 약 0.5초 안에 실패가 나게 한다.
        /// (초기 RTT 는 시스템 기본값 유지. 지원하지 않는 OS 에서는 무시하고 기본 동작을 따른다)
        /// </summary>
        private static void LimitSynRetransmissions(Socket client)
        {
            try
            {
                // TCP_INITIAL_RTO_PARAMETERS { USHORT Rtt; UCHAR MaxSynRetransmissions; }
                byte[] param = new byte[4];
                param[0] = 0xFF; // Rtt = TCP_INITIAL_RTO_UNSPECIFIED_RTT (0xFFFF)
                param[1] = 0xFF;
                param[2] = 1;    // MaxSynRetransmissions
                client.IOControl(SIO_TCP_INITIAL_RTO, param, null);
            }
            catch (Exception)
            {
            }
        }

        private void ConnectCallback(IAsyncResult ar)
        {
            try
            {
                // Retrieve the socket from the state object.
                Socket client = (Socket)ar.AsyncState;

                // Complete the connection. (실패하면 예외가 난다)
                client.EndConnect(ar);
            }
            catch (Exception E)
            {
                //LogFile.LogExceptionErr(E.ToString());
                Console.WriteLine(E.ToString());
            }
            finally
            {
                // Signal that the connection attempt has finished.
                connectDone.Set();
            }
        }

        public void Send(Socket client, String data)
        {
            Socket sock = _client;
            if (sock == null)
            {
                return;
            }

            // Convert the string data to byte data using ASCII encoding.
            //byte[] byteData = Encoding.ASCII.GetBytes(data);
            byte[] byteData = Encoding.GetEncoding(_strEncoding).GetBytes(data);

            try
            {
                // Begin sending the data to the remote device.
                sock.BeginSend(byteData, 0, byteData.Length, 0,
                    new AsyncCallback(SendCallback), sock);
            }
            catch (Exception E)
            {
                Console.WriteLine(E.ToString());
                // 호출한 스레드는 명령 lock 을 잡고 있을 수 있으므로, 끊김 알림은 다른 스레드에서 처리한다.
                ThreadPool.QueueUserWorkItem(_ => HandleDisconnected(sock));
            }
        }

        private void Receive(Socket client)
        {
            try
            {
                // Create the state object.
                StateObject state = new StateObject();
                state.workSocket = client;
                state.decoder = Encoding.GetEncoding(_strEncoding).GetDecoder();

                if (client.Connected)
                {
                    // Begin receiving the data from the remote device.
                    client.BeginReceive(state.buffer, 0, StateObject.BufferSize, 0,
                        new AsyncCallback(ReceiveCallback), state);
                }
            }
            catch (Exception E)
            {
                //LogFile.LogExceptionErr(E.ToString());
                Console.WriteLine(E.ToString());
                HandleDisconnected(client);
            }
        }

        private void SendCallback(IAsyncResult ar)
        {
            try
            {
                // Retrieve the socket from the state object.
                Socket client = (Socket)ar.AsyncState;

                // Complete sending the data to the remote device.
                client.EndSend(ar);
            }
            catch (Exception E)
            {
                //LogFile.LogExceptionErr(E.ToString());
                Console.WriteLine(E.ToString());
            }
        }

        private void ReceiveCallback(IAsyncResult ar)
        {
            StateObject state = (StateObject)ar.AsyncState;
            Socket client = state.workSocket;

            int bytesRead;
            try
            {
                // Read data from the remote device.
                bytesRead = client.EndReceive(ar);
            }
            catch (Exception E)
            {
                // 소켓이 닫혔거나(ObjectDisposedException) 연결이 끊어짐(SocketException)
                Console.WriteLine(E.ToString());
                HandleDisconnected(client);
                return;
            }

            if (bytesRead <= 0)
            {
                // 원격에서 연결을 닫음
                HandleDisconnected(client);
                return;
            }

            try
            {
                char[] chars = new char[state.decoder.GetCharCount(state.buffer, 0, bytesRead)];
                int charCount = state.decoder.GetChars(state.buffer, 0, bytesRead, chars, 0);
                state.sb.Append(chars, 0, charCount);

                // 버퍼에 완성된 메시지가 있는 동안 모두 꺼내 처리하고, 남은 부분은 다음 수신을 위해 보존한다.
                foreach (string message in ExtractMessages(state.sb, _strParseContentStart, _strParseContentEnd))
                {
                    DataReceiveHandler handler = dataReceiveEvent;
                    if (handler != null)
                    {
                        try
                        {
                            handler(client, message);
                        }
                        catch (Exception E)
                        {
                            //LogFile.LogExceptionErr(E.ToString());
                            Console.WriteLine(E.ToString());
                        }
                    }
                }
            }
            catch (Exception E)
            {
                Console.WriteLine(E.ToString());
                state.sb.Clear();
            }

            if (_client != client)
            {
                // Disconnect() 로 이미 닫힌 소켓에는 다시 수신을 걸지 않는다.
                return;
            }

            try
            {
                // Get the rest of the data.
                client.BeginReceive(state.buffer, 0, StateObject.BufferSize, 0,
                    new AsyncCallback(ReceiveCallback), state);
            }
            catch (Exception E)
            {
                Console.WriteLine(E.ToString());
                HandleDisconnected(client);
            }
        }

        /// <summary>
        /// 받은 문자열 버퍼에서 start ~ end 로 둘러싸인 완성된 메시지를 모두 꺼낸다.
        /// 꺼낸 메시지와 그 앞의 쓰레기 데이터는 버퍼에서 지우고, 아직 끝나지 않은 뒷부분은 남긴다.
        /// end 앞에 start 가 없으면(앞부분이 유실된 조각) 그 end 까지 버린다.
        /// </summary>
        internal static System.Collections.Generic.List<string> ExtractMessages(StringBuilder sb, string start, string end)
        {
            System.Collections.Generic.List<string> messages = new System.Collections.Generic.List<string>();
            if (sb.Length == 0 || string.IsNullOrEmpty(end))
            {
                return messages;
            }

            string content = sb.ToString();
            int consumed = 0;

            while (consumed < content.Length)
            {
                int endIndex = content.IndexOf(end, consumed, StringComparison.Ordinal);
                if (endIndex < 0)
                {
                    break;
                }

                int startIndex;
                if (string.IsNullOrEmpty(start))
                {
                    startIndex = consumed;
                }
                else
                {
                    // end 바로 앞에 있는 가장 가까운 start 를 찾는다. (앞에 잘린 메시지가 있으면 건너뜀)
                    startIndex = -1;
                    int searchLength = endIndex - consumed;
                    if (searchLength >= start.Length)
                    {
                        startIndex = content.LastIndexOf(start, endIndex - 1, searchLength, StringComparison.Ordinal);
                    }
                }

                int messageEnd = endIndex + end.Length;
                if (startIndex >= 0)
                {
                    messages.Add(content.Substring(startIndex, messageEnd - startIndex));
                }

                consumed = messageEnd;
            }

            if (consumed > 0)
            {
                sb.Remove(0, consumed);
            }

            return messages;
        }

        /// <summary>
        /// 현재 소켓의 연결 끊김을 한 번만 처리한다. 이미 Disconnect() 되었거나 처리된 소켓이면 무시한다.
        /// </summary>
        private void HandleDisconnected(Socket client)
        {
            if (client == null)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _client, null, client) != client)
            {
                return;
            }

            CloseSocket(client);
            _enStatus = ClientStatus.None;

            DisconnectedHandler handler = disconnectedEvent;
            if (handler != null)
            {
                try
                {
                    handler(client);
                }
                catch (Exception E)
                {
                    Console.WriteLine(E.ToString());
                }
            }
        }
    }
}
