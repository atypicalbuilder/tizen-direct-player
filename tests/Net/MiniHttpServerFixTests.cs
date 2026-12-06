using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using Ru7100.Core.Net;
using Xunit;

namespace Ru7100.Tests.Net
{
    /// Regressions from the 2026-11-30 review.
    public class MiniHttpServerFixTests
    {
        /// A connection the peer reset before it was set up (socket options throw) was never counted as open, but its
        /// cleanup decremented Open anyway: the count drifted below zero and MaxConnections admitted more than its limit.
        [Fact]
        public async Task AConnectionThatFailsBeforeItIsCountedLeavesTheOpenCountAlone()
        {
            var server = new MiniHttpServer(new[] { (new IPEndPoint(IPAddress.Loopback, 0), true) }, (request, response) => Task.CompletedTask);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Dispose();   // socket.NoDelay now throws, as on a socket the peer already reset
            var run = (Task)typeof(MiniHttpServer).GetMethod("RunConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(server, new object[] { socket });
            await run;
            Assert.Equal(0, server.Stats.Open);
            Assert.True(server.Stats.Faults >= 0);
            server.Dispose();
        }
    }
}
