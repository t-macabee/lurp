using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lurp.Parity.Shared;

namespace Lurp.Tests;

public sealed class EvalHarnessProcessTests : IntegrationTestBase
{
    [Fact]
    public async Task ProxyFiltersAndLogs()
    {
        var root = TestRepoRoot.Find();
        var evalDll = Path.Combine(root, "scripts", "eval", "bin", "Release", "net10.0", "eval.dll");
        Assert.True(File.Exists(evalDll), $"missing {evalDll}");
        var lurpDll = Path.Combine(root, "src", "bin", "Release", "net10.0", "Lurp.dll");
        Assert.True(File.Exists(lurpDll), $"missing {lurpDll}");

        await IndexFullAsync("ProxyFixture", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace ProxyFixture; public static class Anchor { public static void Go() { } }\n"
        });
        var logPath = Path.Combine(TestDir, "proxy.jsonl");
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(evalDll);
        psi.ArgumentList.Add("proxy");
        psi.ArgumentList.Add("--log");
        psi.ArgumentList.Add(logPath);
        psi.ArgumentList.Add("--arm");
        psi.ArgumentList.Add("C");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add("dotnet");
        psi.ArgumentList.Add(lurpDll);
        psi.ArgumentList.Add("--mode=serve");
        psi.ArgumentList.Add($"--output-dir={TestDir}");
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start proxy");
        var stderr = process.StandardError.ReadToEndAsync();
        var received = new List<string>();
        var sent = new List<string>();
        var client = new McpStdioClient(process, line =>
        {
            lock (received)
                received.Add(line);
        });

        async Task<string> SendAndWaitAsync(string line, int id)
        {
            lock (sent)
                sent.Add(line);
            await client.SendLineAsync(line);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                lock (received)
                {
                    foreach (var response in received)
                    {
                        using var document = JsonDocument.Parse(response);
                        if (document.RootElement.TryGetProperty("id", out var idElement) && idElement.TryGetInt32(out var responseId) && responseId == id)
                            return response;
                    }
                }
                await Task.Delay(50);
            }
            throw new TimeoutException($"no response for id {id}");
        }

        var initLine = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "eval-process-test", version = "1.0" } }
        });
        var initResponse = await SendAndWaitAsync(initLine, 1);
        Assert.Contains("\"result\"", initResponse);
        var initialized = JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized", @params = new { } });
        lock (sent)
            sent.Add(initialized);
        await client.SendLineAsync(initialized);
        var listResponse = await SendAndWaitAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/list",
            @params = new { }
        }), 2);
        var contextResponse = await SendAndWaitAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new { name = "lurp_context", arguments = new { } }
        }), 3);

        using (var listDocument = JsonDocument.Parse(listResponse))
        {
            var tools = listDocument.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString()).OrderBy(name => name, StringComparer.Ordinal).ToList();
            Assert.Equal(["lurp_query", "lurp_refresh", "lurp_status"], tools);
        }
        using (var contextDocument = JsonDocument.Parse(contextResponse))
        {
            Assert.True(contextDocument.RootElement.TryGetProperty("error", out var error));
            Assert.Contains("not available in arm C", error.GetRawText());
        }
        Assert.Equal(4, sent.Count);

        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        _ = stderr;
        Assert.True(File.Exists(logPath));
        var logEntries = File.ReadAllLines(logPath)
            .Where(line => line.Length > 0)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(entry => entry.GetProperty("direction").GetString() != "stderr")
            .ToList();
        var expectedBytes = new List<long>();
        lock (sent)
            expectedBytes.AddRange(sent.Select(line => (long)Encoding.UTF8.GetByteCount(line)));
        lock (received)
            expectedBytes.AddRange(received.Select(line => (long)Encoding.UTF8.GetByteCount(line)));
        Assert.Equal(expectedBytes.Count, logEntries.Count);
        var loggedBytes = logEntries.Select(entry => entry.GetProperty("raw_bytes").GetInt64()).OrderBy(value => value).ToList();
        expectedBytes.Sort();
        Assert.Equal(expectedBytes, loggedBytes);
    }
}
