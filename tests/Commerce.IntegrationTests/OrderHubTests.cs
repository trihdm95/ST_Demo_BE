using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

public sealed partial class PurchaseHttpTests
{
    [Fact]
    public async Task PrivateHubAllowsOnlyTheCustomerWhoOwnsTheOrderToWatchIt()
    {
        await using var setup = await CreateStock(2);
        using var buyer = await setup.Host.SignInAsync("user1");
        using var other = await setup.Host.SignInAsync("user2");
        var order = await Read(await Buy(buyer, setup.Variant, 1, "watch-order"), System.Net.HttpStatusCode.Created);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ownResult = await WatchOrder(buyer, order.Id, timeout.Token);
        Assert.False(ownResult.TryGetProperty("error", out _));
        var denied = await WatchOrder(other, order.Id, timeout.Token);
        Assert.True(denied.TryGetProperty("error", out _));

        async Task<JsonElement> WatchOrder(HttpClient signedIn, Guid orderId, CancellationToken token)
        {
            var client = setup.Host.Server.CreateWebSocketClient();
            client.ConfigureRequest = request => request.Headers.Authorization = signedIn.DefaultRequestHeaders.Authorization!.ToString();
            using var socket = await client.ConnectAsync(new Uri("ws://localhost/hubs/orders"), token);
            await Send(socket, """{"protocol":"json","version":1}""", token);
            Assert.Equal("{}", await Receive(socket, token));
            await Send(socket, JsonSerializer.Serialize(new { type = 1, invocationId = "1", target = "WatchOrder", arguments = new[] { orderId } }), token);
            while (true)
            {
                using var frame = JsonDocument.Parse(await Receive(socket, token));
                if (frame.RootElement.TryGetProperty("invocationId", out var invocation) && invocation.GetString() == "1")
                    return frame.RootElement.Clone();
            }
        }
    }

    private static Task Send(WebSocket socket, string json, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json + '\u001e')), WebSocketMessageType.Text, true, token);

    private static async Task<string> Receive(WebSocket socket, CancellationToken token)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
            message.Write(buffer, 0, frame.Count);
        }
        while (!frame.EndOfMessage);
        return Encoding.UTF8.GetString(message.ToArray()).TrimEnd('\u001e');
    }
}
