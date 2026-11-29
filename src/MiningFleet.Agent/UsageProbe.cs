using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using MiningFleet.Contracts;

namespace MiningFleet.Agent;

/// <summary>
/// Makes the observations a stand-down rule needs — is that port carrying traffic, is that program
/// running — and reduces them to a yes or no through <see cref="GpuPauseRule.Evaluate"/>.
///
/// Shared by the card's rule and the CPU miner's so the two cannot drift apart. They watch the same
/// kinds of thing for the same reason: somebody is at this machine and wants it. What differs is
/// only what each gives up in response.
/// </summary>
public static class UsageProbe
{
    public const int OllamaDefaultPort = 11434;
    private const long OllamaCacheMs = 2000;

    private static readonly HttpClient OllamaHttp = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromMilliseconds(800),
    };

    private static readonly object OllamaCacheGate = new();
    private static int _cachedOllamaPort;
    private static long _cachedOllamaTickMs;
    private static IReadOnlyCollection<string>? _cachedOllamaModels;

    /// <summary>
    /// Whether anything the rule watches is in use. Null means the observation could not be made,
    /// and a caller must hold its decision rather than read the silence as quiet.
    /// </summary>
    public static (bool Busy, string Description)? Observe(GpuPauseRuleDto rule)
    {
        try
        {
            var loadedModels = rule.TcpPort is OllamaDefaultPort ? ProbeOllamaLoadedModels(OllamaDefaultPort) : null;
            var connections = loadedModels is null ? OpenConnections(rule.TcpPort) : 0;
            return GpuPauseRule.Evaluate(rule, connections, RunningAmong(rule.Processes), loadedModels);
        }
        catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Queries Ollama's <c>/api/ps</c> on the listening endpoint(s) for <paramref name="port"/>.
    /// Returns the loaded model names (empty when Ollama is idle) or <c>null</c> when nothing
    /// is listening or the endpoint does not look like Ollama, letting the caller fall back to TCP.
    /// </summary>
    internal static IReadOnlyCollection<string>? ProbeOllamaLoadedModels(int port)
    {
        var nowMs = Environment.TickCount64;
        lock (OllamaCacheGate)
        {
            if (_cachedOllamaPort == port && nowMs - _cachedOllamaTickMs < OllamaCacheMs)
                return _cachedOllamaModels;
        }

        IReadOnlyCollection<string>? result = null;
        foreach (var uri in OllamaPsCandidateUris(port))
        {
            try
            {
                using var response = OllamaHttp.GetAsync(uri).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode) continue;
                var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                var parsed = ParseOllamaLoadedModels(json);
                if (parsed is not null)
                {
                    result = parsed;
                    break;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                // Try the next bound address or fall back to raw TCP connection count.
            }
        }

        lock (OllamaCacheGate)
        {
            _cachedOllamaPort = port;
            _cachedOllamaTickMs = Environment.TickCount64;
            _cachedOllamaModels = result;
        }

        return result;
    }

    internal static IReadOnlyList<Uri> OllamaPsCandidateUris(int port)
    {
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        var hosts = new List<string>();
        foreach (var ep in listeners)
        {
            if (ep.Port != port) continue;
            var host = ep.Address.Equals(IPAddress.Any) ? "127.0.0.1"
                : ep.Address.Equals(IPAddress.IPv6Any) ? "[::1]"
                : ep.Address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ep.Address}]"
                : ep.Address.ToString();
            if (!hosts.Contains(host, StringComparer.OrdinalIgnoreCase))
                hosts.Add(host);
        }

        // Prefer loopback when multiple listeners exist for the same port.
        hosts.Sort((a, b) => IsLoopbackHost(b).CompareTo(IsLoopbackHost(a)));
        return hosts.Select(h => new Uri($"http://{h}:{port}/api/ps")).ToArray();
    }

    private static int IsLoopbackHost(string host) =>
        host is "127.0.0.1" or "[::1]" ? 1 : 0;

    /// <summary>
    /// Parses Ollama's <c>/api/ps</c> JSON payload. Returns <c>null</c> when the payload does not
    /// contain a <c>models</c> array so non-Ollama services on the port fall back to TCP count.
    /// </summary>
    public static IReadOnlyList<string>? ParseOllamaLoadedModels(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
                return null;

            if (models.GetArrayLength() == 0) return [];

            var names = new List<string>();
            foreach (var item in models.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()
                    : item.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString()
                        : null;
                names.Add(string.IsNullOrWhiteSpace(name) ? "loaded" : name.Trim());
            }
            return names;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Established connections to the watched port, or zero when no port is watched.
    ///
    /// Read straight from the TCP table rather than through a cmdlet or WMI: measured on
    /// mks68i7rtx, Get-NetTCPConnection returns nothing at all from a service context.
    ///
    /// Matched on the local port across every address, deliberately not on loopback. Ollama binds
    /// the node's tailnet address, and a watchdog watching 127.0.0.1 sees nothing and reports a
    /// mining duty cycle of 100% forever.
    /// </summary>
    public static int OpenConnections(int? port) =>
        port is not { } watched
            ? 0
            : IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpConnections()
                .Count(c => c.LocalEndPoint.Port == watched && c.State == TcpState.Established);

    /// <summary>
    /// Which of the watched process names are running, from one snapshot of the process table.
    ///
    /// Taken once rather than per name because this runs every second: GetProcessesByName walks
    /// every process on the machine for each call, so a rule naming four games would walk it four
    /// times over to answer one question.
    /// </summary>
    public static IReadOnlyCollection<string> RunningAmong(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return [];

        var snapshot = Process.GetProcesses();
        try
        {
            return names
                .Where(name => snapshot.Any(p => string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        }
        finally
        {
            foreach (var process in snapshot) process.Dispose();
        }
    }
}
