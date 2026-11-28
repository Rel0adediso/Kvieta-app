using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kvieta.App.Services;

internal static class ManagerRelayInteropChecks
{
    public static async Task RunAsync(Uri origin)
    {
        await using ManagerDeviceRelayServer server = await ManagerDeviceRelayServer.StartAsync("test", DateTimeOffset.UtcNow.AddMinutes(1),
            (request, _) => Task.FromResult(request.Method == "POST" && request.Path == "/test/api" && request.Body == "sample"
                ? new LocalNetworkHttpResponse(HttpStatusCode.OK, new { accepted = true }, StopAfterResponse: true)
                : new LocalNetworkHttpResponse(HttpStatusCode.BadRequest)), origin);
        Uri browser = server.GetBrowserUri("test");
        Dictionary<string, string> invitation = browser.Fragment.TrimStart('#').Split('&')
            .Select(item => item.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        if (browser.Query.Length != 0 || browser.AbsolutePath != "/manager")
            throw new InvalidOperationException("The manager invitation must keep its credentials in the URL fragment.");

        string room = invitation["room"];
        string requestId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using AesGcm aes = new(Convert.FromHexString(invitation["key"]), 16);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new { method = "POST", body = "sample" });
        byte[] packed = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(packed.AsSpan(0, 12));
        byte[] Associated(string direction) =>
            Encoding.UTF8.GetBytes($"kvieta-manager-relay-v1\n{room}\n{requestId}\n{direction}");
        aes.Encrypt(packed.AsSpan(0, 12), plain, packed.AsSpan(12, plain.Length),
            packed.AsSpan(12 + plain.Length), Associated("request"));

        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", invitation["token"]);
        Uri api = new(origin, $"/v1/manager/{room}/");
        using HttpResponseMessage submitted = await http.PostAsJsonAsync(new Uri(api, "requests"),
            new { id = requestId, box = Convert.ToBase64String(packed) });
        submitted.EnsureSuccessStatusCode();

        for (int attempt = 0; attempt < 30; attempt++)
        {
            using HttpResponseMessage response = await http.GetAsync(new Uri(api, "response/" + requestId));
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                await Task.Delay(200);
                continue;
            }

            response.EnsureSuccessStatusCode();
            using JsonDocument outer = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            packed = Convert.FromBase64String(outer.RootElement.GetProperty("box").GetString()!);
            plain = new byte[packed.Length - 28];
            aes.Decrypt(packed.AsSpan(0, 12), packed.AsSpan(12, plain.Length),
                packed.AsSpan(12 + plain.Length), plain, Associated("response"));
            using JsonDocument result = JsonDocument.Parse(plain);
            if (result.RootElement.GetProperty("status").GetInt32() != 200 ||
                !result.RootElement.GetProperty("payload").GetProperty("accepted").GetBoolean() ||
                result.RootElement.GetProperty("deviceScope").GetString() is not { Length: 64 })
                throw new InvalidOperationException("The desktop did not process the protected manager request.");
            Console.WriteLine("Manager relay encrypted request and response passed.");
            return;
        }

        throw new TimeoutException("The manager relay did not return a response.");
    }
}
