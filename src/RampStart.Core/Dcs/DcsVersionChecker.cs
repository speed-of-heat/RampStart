using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RampStart.Core.Dcs;

public sealed record DcsVersionInfo(
    string? InstalledVersion, string? Branch, string? LatestVersion, bool UpdateAvailable, string? Note);

/// <summary>
/// Compares the installed DCS version (autoupdate.cfg) with the latest stable version published on
/// updates.digitalcombatsimulator.com. ED have said that page is generated from the public
/// repository, so a version shown there is already downloadable.
/// </summary>
public static class DcsVersionChecker
{
    public const string DefaultUrl = "https://updates.digitalcombatsimulator.com/";

    /// <summary>The page is ~30 KB; anything near this is not the page we expect.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,           // .NET never follows an https → http redirect
            MaxAutomaticRedirections = 3,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            UseCookies = false,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = MaxResponseBytes };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RampStart/0.1 (+https://github.com/speed-of-heat/RampStart)");
        return c;
    }

    /// <summary>null if the URL is an absolute https URL, else the reason it isn't usable.</summary>
    public static string? CheckUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return $"\"{url}\" is not an absolute URL";
        if (u.Scheme != Uri.UriSchemeHttps) return $"\"{url}\" must use https";
        return null;
    }

    /// <summary>Version and branch from &lt;install&gt;\autoupdate.cfg (JSON).</summary>
    public static (string? Version, string? Branch) ReadInstalled(string installPath)
    {
        var cfg = Path.Combine(installPath, "autoupdate.cfg");
        if (!File.Exists(cfg)) return (null, null);
        using var doc = JsonDocument.Parse(File.ReadAllText(cfg), new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        string? Get(string name) =>
            doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return (Get("version"), Get("branch"));
    }

    /// <summary>The version number following "Latest stable version" on the updates page.</summary>
    public static async Task<string?> FetchLatestStableAsync(string url, CancellationToken ct)
    {
        if (CheckUrl(url) is { } bad) throw new HttpRequestException(bad);
        string html;
        try { html = await GetCappedStringAsync(url, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("timed out");
        }
        var i = html.IndexOf("Latest stable version", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var m = Regex.Match(html[i..], @"\d+\.\d+\.\d+\.\d+(?:\.\d+)?");
        return m.Success ? m.Value : null;
    }

    /// <summary>
    /// GET over https only, reading at most <see cref="MaxResponseBytes"/>; larger responses are
    /// refused (Content-Length up front, and counted while reading for chunked responses).
    /// </summary>
    private static async Task<string> GetCappedStringAsync(string url, CancellationToken outer)
    {
        // HttpClient.Timeout stops at the headers when streaming, so bound the whole exchange here.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        if (resp.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
            throw new HttpRequestException($"redirected to a non-https address ({final.Host})");
        if (resp.Content.Headers.ContentLength > MaxResponseBytes)
            throw new HttpRequestException($"response too large ({resp.Content.Headers.ContentLength} bytes)");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > MaxResponseBytes)
                throw new HttpRequestException($"response larger than {MaxResponseBytes / 1024} KB");
            buffer.Write(chunk, 0, n);
        }
        var charset = resp.Content.Headers.ContentType?.CharSet;
        var enc = System.Text.Encoding.UTF8;
        try { if (!string.IsNullOrWhiteSpace(charset)) enc = System.Text.Encoding.GetEncoding(charset.Trim('"')); }
        catch (ArgumentException) { }
        return enc.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Numeric, part-by-part comparison ("2.9.32.30490" vs "2.9.27.25340.1"). Missing parts count as 0.</summary>
    public static int Compare(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            long x = i < pa.Length && long.TryParse(pa[i], out var vx) ? vx : 0;
            long y = i < pb.Length && long.TryParse(pb[i], out var vy) ? vy : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    public static async Task<DcsVersionInfo> CheckAsync(string installPath, string url, CancellationToken ct)
    {
        var (installed, branch) = ReadInstalled(installPath);
        if (installed is null)
            return new(null, branch, null, false, $"Couldn't read the installed version from {Path.Combine(installPath, "autoupdate.cfg")}");

        if (branch != null && !branch.Equals("release", StringComparison.OrdinalIgnoreCase))
            return new(installed, branch, null, false,
                $"Branch \"{branch}\" isn't covered: the updates page only lists the stable (release) version");

        var latest = await FetchLatestStableAsync(url, ct);
        if (latest is null)
            return new(installed, branch, null, false, $"Couldn't find the latest version on {url}");

        return new(installed, branch, latest, Compare(latest, installed) > 0, null);
    }

    /// <summary>Open DCS's own updater (interactive, so the user confirms the update there).</summary>
    public static void LaunchUpdater(string installPath)
    {
        var exe = new[] { "bin", "bin-mt" }
            .Select(d => Path.Combine(installPath, d, "DCS_updater.exe"))
            .FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"DCS_updater.exe not found under {installPath}\\bin");
        Log.Info($"Starting DCS updater: \"{exe}\" update");
        Process.Start(new ProcessStartInfo(exe, "update")
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        })?.Dispose();
    }
}
