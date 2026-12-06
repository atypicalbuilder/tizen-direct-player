using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Ru7100Probe.Utp;
using Xunit;

namespace Ru7100.Tests.Utp
{
    /// Regressions from the 2026-11-30 review.
    public class UtpFixTests
    {
        private static readonly IPEndPoint A = new IPEndPoint(IPAddress.Parse("10.0.0.1"), 6881);
        private static readonly IPEndPoint B = new IPEndPoint(IPAddress.Parse("10.0.0.2"), 6881);

        /// A connected pair whose initiator sent its SYN with seq 500, so the responder expects DATA 501 next.
        private static (SimNetwork net, UtpContext server, UtpConnection accepted) Connected()
        {
            var options = new UtpOptions { InitialSeqNr = 500 };
            var net = new SimNetwork(1, 1_000_000);
            var client = net.AddHost(A, options);
            var server = net.AddHost(B, options);
            var accepted = new List<UtpConnection>();
            server.Accepted += accepted.Add;
            var connection = client.Connect(B);
            Assert.True(net.RunUntil(() => connection.ConnectTask.IsCompleted && accepted.Count > 0, 10));
            return (net, server, accepted.Single());
        }

        private static byte[] Data(UtpConnection to, ushort seq, byte[] payload)
        {
            var datagram = new byte[UtpWire.HeaderSize + payload.Length];
            UtpHeader.Write(datagram, 0, UtpWire.TypeData, 0, to.ReceiveId, 0, 0, 1 << 20, seq, 0);
            Buffer.BlockCopy(payload, 0, datagram, UtpWire.HeaderSize, payload.Length);
            return datagram;
        }

        private static byte[] ReadAll(UtpConnection connection)
        {
            var output = new MemoryStream();
            var scratch = new byte[64 * 1024];
            int n;
            while ((n = connection.Read(scratch)) > 0)
                output.Write(scratch, 0, n);
            return output.ToArray();
        }

        /// The UDP socket receives datagrams up to 64 KiB while pooled buffers hold 2 KiB: a payload larger than that
        /// (jumbo frames, a misbehaving peer) threw from the copy after ack_nr had already moved past it.
        [Fact]
        public void AnInOrderPayloadLargerThanAPooledBufferIsDelivered()
        {
            var (_, server, accepted) = Connected();
            var payload = Transfer.Pattern(4000, 7);
            var datagram = Data(accepted, 501, payload);
            server.Receive(datagram, 0, datagram.Length, A);
            Assert.Equal(payload, ReadAll(accepted));
        }

        /// Review item #4 (rejected): the zero-window probe is a one-packet DATA, as libutp's zerowindow timer does
        /// (max_window_user = PACKET_SIZE). A STATE packet is never acknowledged in uTP, so it could not bring back a
        /// lost window update; the sender would sit until the peer's keep-alive (29 s). This guards that recovery.
        [Fact]
        public void ALostWindowUpdateIsRecoveredByTheZeroWindowProbe()
        {
            var options = new UtpOptions { ReceiveBufferBytes = 64 * 1024 };
            var net = new SimNetwork(3, 1_000_000);
            var a = net.AddHost(A, options);
            var b = net.AddHost(B, options);
            var accepted = new List<UtpConnection>();
            b.Accepted += accepted.Add;
            var client = a.Connect(B);
            Assert.True(net.RunUntil(() => client.ConnectTask.IsCompleted && accepted.Count > 0, 10));
            var server = accepted.Single();
            var data = Transfer.Pattern(300_000, 4);
            var write = client.WriteAsync(data);              // as MonoTorrent writes: one pending write
            var received = new MemoryStream();
            var scratch = new byte[64 * 1024];
            var reading = false;
            void Read()
            {
                int n;
                while (reading && (n = server.Read(scratch)) > 0)
                    received.Write(scratch, 0, n);
            }
            net.Run(3, Read);                                 // the reader is full: the sender sees a zero window
            Assert.False(write.IsCompleted);
            net.Link(B, A).Down = true;                       // the reader drains, and its window update is lost
            reading = true;
            net.Run(0.5, Read);
            net.Link(B, A).Down = false;
            Assert.True(net.RunUntil(() => received.Length == data.Length, 10, Read), $"{received.Length}/{data.Length} {client}");
            Assert.Equal(data, received.ToArray());
            Assert.Equal(UtpConnectionState.Connected, client.State);
        }

        [Fact]
        public void AnOutOfOrderPayloadLargerThanAPooledBufferIsHeldAndDeliveredInOrder()
        {
            var (_, server, accepted) = Connected();
            var first = Transfer.Pattern(4000, 1);
            var second = Transfer.Pattern(5000, 2);
            var late = Data(accepted, 502, second);
            server.Receive(late, 0, late.Length, A);          // a hole before it: held in the reorder ring
            var hole = Data(accepted, 501, first);
            server.Receive(hole, 0, hole.Length, A);
            Assert.Equal(first.Concat(second).ToArray(), ReadAll(accepted));
        }
    }
}
