using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using NUnit.Framework;

using UnityEngine.TestTools;
using MCPForUnity.Editor.Services.Transport.Transports;

namespace MCPForUnityTests.Editor.Services
{
    /// <summary>
    /// Legacy brokers reconnect and resend when a command times out. Running the
    /// original and its retry separately would duplicate side effects (#1130).
    /// </summary>
    [TestFixture]
    public class StdioBrokerResendTests
    {
        private const int ConnectTimeoutMs = 5000;
        private const int ReadTimeoutMs = 10000;

        [Test]
        public void IsBrokerResend_RequiresMatchingPayloadAndDisconnectedOwner()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using var broker = new TcpClient();
                broker.Connect((IPEndPoint)listener.LocalEndpoint);
                using var owner = listener.AcceptTcpClient();
                using var second = new TcpClient();
                second.Connect((IPEndPoint)listener.LocalEndpoint);
                using var incoming = listener.AcceptTcpClient();

                Assert.IsFalse(StdioBridgeHost.IsBrokerResend("a", owner, "a", incoming),
                    "Two live clients can independently submit identical requests.");

                broker.Close();
                Assert.IsTrue(owner.Client.Poll(1_000_000, SelectMode.SelectRead), "Expected peer close");
                Assert.IsTrue(StdioBridgeHost.IsBrokerResend("a", owner, "a", incoming));
                Assert.IsFalse(StdioBridgeHost.IsBrokerResend("a", owner, "b", incoming));
                Assert.IsFalse(StdioBridgeHost.IsBrokerResend("a", owner, "a", owner));
                Assert.IsFalse(StdioBridgeHost.IsBrokerResend("a", null, "a", incoming));
                Assert.IsFalse(StdioBridgeHost.IsBrokerResend("a", owner, "a", null));
            }
            finally
            {
                listener.Stop();
            }
        }

        [UnityTest]
        public IEnumerator IdenticalCommandResentOnNewConnection_IsQueuedOnce()
        {
            if (!StdioBridgeHost.IsRunning)
            {
                Assert.Ignore("StdioBridgeHost is not running; skipping broker-resend test.");
                yield break;
            }

            int port = StdioBridgeHost.GetCurrentPort();
            // MCP polls this same bridge while the test runs. Identify only our command,
            // so unrelated get_test_job traffic does not look like a duplicate resend.
            string commandJson = "{\"type\":\"read_console\",\"test_nonce\":\""
                + Guid.NewGuid().ToString("N") + "\",\"params\":{\"action\":\"get\",\"count\":1}}";
            byte[] command = Encoding.UTF8.GetBytes(commandJson);

            // Keep the main thread from draining the queue until the socket handlers finish.
            using (var first = Connect(port))
            {
                SendFrame(first.GetStream(), command);
                Assert.IsTrue(SpinWait.SpinUntil(() => QueuedOwner(commandJson) != null, ConnectTimeoutMs));
                var original = QueuedOwner(commandJson);
                first.Close();
                Assert.IsTrue(original.Client.Poll(1_000_000, SelectMode.SelectRead), "Expected peer close");

                using var retry = Connect(port);
                SendFrame(retry.GetStream(), command);
                Assert.IsTrue(SpinWait.SpinUntil(() =>
                {
                    var owner = QueuedOwner(commandJson);
                    return owner != null && owner != original;
                }, ConnectTimeoutMs), "The retry should take ownership of the single queued command.");
            }

            for (int i = 0; i < 120 && QueuedOwner(commandJson) != null; i++)
                yield return null;
            Assert.IsNull(QueuedOwner(commandJson), "Command did not drain");
        }

        private static TcpClient QueuedOwner(string commandJson)
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            var queueField = typeof(StdioBridgeHost).GetField("commandQueue", flags);
            var lockField = typeof(StdioBridgeHost).GetField("lockObj", flags);
            lock (lockField.GetValue(null))
            {
                var queue = (IDictionary)queueField.GetValue(null);
                return queue.Values.Cast<QueuedCommand>().SingleOrDefault(q => q.CommandJson == commandJson)?.Owner;
            }
        }

        private static TcpClient Connect(int port)
        {
            var client = new TcpClient();
            Assert.IsTrue(client.ConnectAsync("127.0.0.1", port).Wait(ConnectTimeoutMs), "connect timed out");
            client.ReceiveTimeout = ReadTimeoutMs;
            string handshake = ReadLine(client.GetStream(), ReadTimeoutMs);
            Assert.That(handshake, Does.Contain("FRAMING=1"), "expected the framing handshake");
            return client;
        }

        private static string ReadLine(NetworkStream stream, int timeoutMs)
        {
            stream.ReadTimeout = timeoutMs;
            var sb = new StringBuilder();
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow <= deadline)
            {
                int b = stream.ReadByte();
                if (b < 0) throw new IOException("Connection closed while reading handshake");
                if (b == '\n') return sb.ToString();
                sb.Append((char)b);
            }
            throw new TimeoutException("Timed out reading handshake line");
        }

        private static void SendFrame(NetworkStream stream, byte[] payload)
        {
            byte[] header = new byte[8];
            ulong len = (ulong)payload.LongLength;
            for (int i = 0; i < 8; i++)
                header[i] = (byte)(len >> (56 - 8 * i));
            stream.Write(header, 0, 8);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }
    }
}
