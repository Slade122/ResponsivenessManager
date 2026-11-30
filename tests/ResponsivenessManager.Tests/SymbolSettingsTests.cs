using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection.PortableExecutable;
using System.Text;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Services;

namespace ResponsivenessManager.Tests;

public sealed class SymbolSettingsTests
{
    [Fact]
    public void ConfigurationRoundTripsAndReportsSaveFailures()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-symbol-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "settings.json");
            var symbols = new SymbolSettings
            {
                CacheDirectory = Path.Combine(root, "cache"),
                LocalDirectories = [Path.Combine(root, "local")],
                DownloadSymbols = true,
                MicrosoftServer = true,
                CustomServers = ["https://symbols.example.invalid/symbols"]
            };
            var settings = new AppSettings { Symbols = symbols };
            Assert.True(settings.TrySave(file, out var error), error);
            var loaded = Assert.IsType<SymbolSettings>(AppSettings.Load(file).Symbols);
            Assert.Equal(symbols.CacheDirectory, loaded.CacheDirectory);
            Assert.Equal(symbols.LocalDirectories, loaded.LocalDirectories);
            Assert.Equal(symbols.CustomServers, loaded.CustomServers);
            Assert.True(loaded.DownloadSymbols);
            Assert.True(loaded.MicrosoftServer);
            var blocked = Path.Combine(root, "blocked");
            Directory.CreateDirectory(blocked);
            Assert.False(settings.TrySave(blocked, out error));
            Assert.False(string.IsNullOrEmpty(error));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SourcesRequireExplicitDownloadsAndRejectUnsafePaths()
    {
        var settings = new SymbolSettings
        {
            CacheDirectory = Path.Combine(Path.GetTempPath(), "cache"),
            LocalDirectories = [Path.Combine(Path.GetTempPath(), "local")],
            MicrosoftServer = true,
            CustomServers = ["https://symbols.example.invalid/symbols"]
        };
        Assert.Null(settings.Validate());
        Assert.DoesNotContain("https:", settings.SymbolPath());
        var enabled = settings with { DownloadSymbols = true };
        Assert.Contains("msdl.microsoft.com", enabled.SymbolPath());
        Assert.Contains("symbols.example.invalid", enabled.SymbolPath());
        Assert.DoesNotContain("msdl.microsoft.com", (enabled with { MicrosoftServer = false }).SymbolPath());
        Assert.NotNull((enabled with { CacheDirectory = @"C:\cache;srv*bad" }).Validate());
        Assert.NotNull((enabled with { CustomServers = ["https://user:password@example.invalid/"] }).Validate());
        Assert.NotNull((enabled with { CustomServers = ["https://example.invalid/?token=secret"] }).Validate());
        Assert.NotNull((enabled with { MicrosoftServer = false, CustomServers = [] }).Validate());
    }

    [Fact]
    public async Task FindCachedSymbol_UsesLocalCacheWithoutContactingServer()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-symbol-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var requests = new ConcurrentQueue<string>();
        var assembly = typeof(SymbolSettingsTests).Assembly.Location;
        using var assemblyStream = File.OpenRead(assembly);
        using var pe = new PEReader(assemblyStream);
        var codeview = pe.ReadCodeViewDebugDirectoryData(pe.ReadDebugDirectory()
            .First(entry => entry.Type == DebugDirectoryEntryType.CodeView));
        var name = Path.GetFileName(codeview.Path);
        var pdbData = await File.ReadAllBytesAsync(Path.ChangeExtension(assembly, ".pdb"));
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch (OperationCanceledException) { break; }
                using (client)
                using (var network = client.GetStream())
                using (var reader = new StreamReader(network, Encoding.ASCII, leaveOpen: true))
                {
                    var first = await reader.ReadLineAsync(stop.Token);
                    if (first is not null) requests.Enqueue(first);
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token))) { }
                    var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {pdbData.Length}\r\nConnection: close\r\n\r\n");
                    await network.WriteAsync(response, stop.Token);
                    await network.WriteAsync(pdbData, stop.Token);
                }
            }
        });
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var current = new SymbolSettings
            {
                CacheDirectory = root,
                MicrosoftServer = false,
                CustomServers = [$"http://127.0.0.1:{port}"]
            };
            var pdb = new TracePdb(name, codeview.Guid, codeview.Age);
            Assert.Null(TraceSymbolizer.FindCachedSymbol(pdb, current.SymbolPath(), TextWriter.Null));
            Assert.Empty(requests);
            var directory = Path.Combine(root, name, codeview.Guid.ToString("N").ToUpperInvariant() + codeview.Age.ToString("X"));
            Directory.CreateDirectory(directory);
            var cached = Path.Combine(directory, name);
            await File.WriteAllBytesAsync(cached, pdbData);
            Assert.Equal(cached, TraceSymbolizer.FindCachedSymbol(pdb, current.SymbolPath(), TextWriter.Null));
            Assert.Empty(requests);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try { await server; } catch (OperationCanceledException) { }
            Directory.Delete(root, true);
        }
    }
}
