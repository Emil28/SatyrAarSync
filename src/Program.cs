using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SatyrAarSync;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            // Enable TLS 1.2 and TLS 1.3 (if supported by OS)
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)12288; } catch { }
        }
        catch { }

        if (args.Any(a => string.Equals(a, "--sync-once", StringComparison.OrdinalIgnoreCase)))
        {
            return RunHeadlessOnce(args);
        }

        var startMinimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SatyrPmcAarSyncShowWindow");
        using var mutex = new Mutex(true, @"Local\SatyrPmcAarSyncMutex", out var isFirstInstance);
        if (!isFirstInstance)
        {
            // Started from a newly downloaded pre-configured ZIP while the app already runs in the tray: save the
            // ZIP's token first (see TryImportPortableConfig), so the running copy switches to it when it comes forward.
            try { _ = new SyncStorage(); } catch { }
            try { showSignal.Set(); } catch { }
            return 0;
        }

        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var mainForm = new MainSyncForm(startMinimized, showSignal);
        Application.Run(mainForm);
        return 0;
    }

    private static int RunHeadlessOnce(string[] args)
    {
        string? serverOverride = GetArgValue(args, "--server");
        string? tokenOverride = GetArgValue(args, "--token");
        string? matchesDirOverride = GetArgValue(args, "--matches-dir");
        string? htmlDirOverride = GetArgValue(args, "--html-dir");
        string? stateDirOverride = GetArgValue(args, "--state-dir");
        string? reportPath = GetArgValue(args, "--report-file");

        var store = new SyncStorage(stateDirOverride);
        var config = store.LoadConfig();
        if (!string.IsNullOrWhiteSpace(serverOverride)) config.ServerUrl = serverOverride!.Trim();
        if (tokenOverride is not null) config.Token = tokenOverride.Trim();

        using var engine = new AarSyncEngine(
            store,
            config,
            matchesDirOverride,
            htmlDirOverride,
            msg => Console.WriteLine(msg),
            (_, _) => { });

        var result = engine.RunSyncPassAsync(CancellationToken.None, skipQuietDelay: true, forceScan: true).GetAwaiter().GetResult();
        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            JsonHelper.WriteToFile(reportPath!, result);
        }

        return result.Unauthorized ? 2 : 0;
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }
}

[DataContract]
internal sealed class SyncConfig
{
    [DataMember(Name = "serverUrl")] public string ServerUrl { get; set; } = "https://satyr.page";
    [DataMember(Name = "token")] public string Token { get; set; } = "";
    [DataMember(Name = "watchHtmlSaved")] public bool WatchHtmlSaved { get; set; } = true;
    [DataMember(Name = "showNotifications")] public bool ShowNotifications { get; set; } = true;
    [DataMember(Name = "minimizedHintShown")] public bool MinimizedHintShown { get; set; }
}

[DataContract]
internal sealed class SyncStateFile
{
    public const int CurrentVersion = 2;

    [DataMember(Name = "version")] public int Version { get; set; }
    [DataMember(Name = "updatedAt")] public string UpdatedAt { get; set; } = "";
    [DataMember(Name = "totalUploaded")] public int TotalUploaded { get; set; }
    [DataMember(Name = "syncedIds")] public List<string> SyncedIds { get; set; } = new List<string>();

    /// <summary>Recordings the server rejected, and when to send them again. Older versions ignore this.</summary>
    [DataMember(Name = "retryLater")] public List<RetryLaterEntry>? RetryLater { get; set; }
}

[DataContract]
internal sealed class RetryLaterEntry
{
    [DataMember(Name = "key")] public string Key { get; set; } = "";
    [DataMember(Name = "retryAt")] public string RetryAt { get; set; } = "";
}

[DataContract]
internal sealed class BatchCheckRequestDto
{
    [DataMember(Name = "matchIds")] public List<string> MatchIds { get; set; } = new List<string>();
}

[DataContract]
internal sealed class BatchCheckResponseDto
{
    [DataMember(Name = "existing")] public List<string>? Existing { get; set; }
    [DataMember(Name = "missing")] public List<string>? Missing { get; set; }
    [DataMember(Name = "authenticatedAs")] public string? AuthenticatedAs { get; set; }
    [DataMember(Name = "error")] public string? Error { get; set; }
}

[DataContract]
internal sealed class BatchMapCheckRequestDto
{
    [DataMember(Name = "mapKeys")] public List<string> MapKeys { get; set; } = new List<string>();
}

[DataContract]
internal sealed class BatchMapCheckResponseDto
{
    [DataMember(Name = "googleDriveEnabled")] public bool GoogleDriveEnabled { get; set; }
    [DataMember(Name = "existing")] public List<string>? Existing { get; set; }
    [DataMember(Name = "missing")] public List<string>? Missing { get; set; }
}

[DataContract]
internal sealed class UploadResponseDto
{
    [DataMember(Name = "matchId")] public string? MatchId { get; set; }
    [DataMember(Name = "aarId")] public string? AarId { get; set; }
    [DataMember(Name = "map")] public string? Map { get; set; }
    [DataMember(Name = "mode")] public string? Mode { get; set; }
    [DataMember(Name = "players")] public int Players { get; set; }
    [DataMember(Name = "updatedPlayers")] public int UpdatedPlayers { get; set; }
    [DataMember(Name = "authenticatedAs")] public string? AuthenticatedAs { get; set; }
    [DataMember(Name = "error")] public string? Error { get; set; }
    [DataMember(Name = "message")] public string? Message { get; set; }
}

[DataContract]
internal sealed class TokenVerifyResponseDto
{
    [DataMember(Name = "valid")] public bool Valid { get; set; }
    [DataMember(Name = "tokenPrefix")] public string? TokenPrefix { get; set; }
    [DataMember(Name = "label")] public string? Label { get; set; }
    [DataMember(Name = "playerName")] public string? PlayerName { get; set; }
    [DataMember(Name = "uploadCount")] public int UploadCount { get; set; }
    [DataMember(Name = "notifyDiscordDm")] public bool NotifyDiscordDm { get; set; }
    [DataMember(Name = "error")] public string? Error { get; set; }
}

[DataContract]
internal sealed class SyncPassResult
{
    [DataMember(Name = "uploaded")] public int Uploaded { get; set; }
    [DataMember(Name = "mapVersionsUploaded")] public int MapVersionsUploaded { get; set; }
    [DataMember(Name = "skippedExisting")] public int SkippedExisting { get; set; }
    [DataMember(Name = "errors")] public int Errors { get; set; }
    [DataMember(Name = "unauthorized")] public bool Unauthorized { get; set; }
    [DataMember(Name = "authenticatedAs")] public string? AuthenticatedAs { get; set; }
    [DataMember(Name = "lastUploadedMatchId")] public string? LastUploadedMatchId { get; set; }
}

internal static class JsonHelper
{
    public static string Serialize<T>(T value)
    {
        var serializer = new DataContractJsonSerializer(typeof(T));
        using var ms = new MemoryStream();
        serializer.WriteObject(ms, value);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static T? Deserialize<T>(string json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var serializer = new DataContractJsonSerializer(typeof(T));
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return serializer.ReadObject(ms) as T;
    }

    public static void WriteToFile<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Write to a sibling temp file first, then atomically overwrite the target so Windows shutdown or
        // crashes mid-write never leave a 0-byte or truncated uploaded-state.json / config.json.
        var tempPath = $"{path}.tmp.{Process.GetCurrentProcess().Id}.{Guid.NewGuid().ToString("N").Substring(0, 8)}";
        try
        {
            File.WriteAllText(tempPath, Serialize(value), new UTF8Encoding(false));
            File.Copy(tempPath, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }
}

internal sealed class SyncStorage
{
    public const string PortableConfigName = "satyr-sync.config.json";
    public const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunRegistryValueName = "SatyrPmcAarSync";
    private const string StateMutexName = @"Local\SatyrPmcAarSyncStateMutex";

    private static T WithStateLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, StateMutexName);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(5000); }
            catch (AbandonedMutexException) { acquired = true; }
            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    internal static string NormalizeHttpServerUrl(string? rawUrl)
    {
        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            var trimmed = rawUrl!.Trim().TrimEnd('/');
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                uri is not null &&
                (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
            {
                return trimmed;
            }
        }
        return "https://satyr.page";
    }

    public string AppDir { get; }
    public string ConfigPath { get; }
    public string StatePath { get; }

    /// <summary>Match ids and file keys the server rejected, with the UTC time to send them again.</summary>
    public Dictionary<string, DateTime> RetryAfterUtc { get; } = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

    public SyncStorage(string? customAppDir = null)
    {
        AppDir = string.IsNullOrWhiteSpace(customAppDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SatyrPMC", "AarSync")
            : customAppDir!;
        Directory.CreateDirectory(AppDir);
        ConfigPath = Path.Combine(AppDir, "config.json");
        StatePath = Path.Combine(AppDir, "uploaded-state.json");
        TryImportPortableConfig();
    }

    private void TryImportPortableConfig()
    {
        try
        {
            var exeDir = AppDomain.CurrentDomain.BaseDirectory;
            if (string.IsNullOrWhiteSpace(exeDir)) return;
            var portablePath = Path.Combine(exeDir, PortableConfigName);
            if (!File.Exists(portablePath)) return;

            var portable = JsonHelper.Deserialize<SyncConfig>(File.ReadAllText(portablePath, Encoding.UTF8));
            if (portable is null) return;

            var portableToken = UnprotectToken(portable.Token);
            SyncConfig? current = null;
            if (File.Exists(ConfigPath))
            {
                try { current = LoadConfig(); } catch { }
            }

            if (current is null || (string.IsNullOrWhiteSpace(current.Token) && !string.IsNullOrWhiteSpace(portableToken)))
            {
                portable.ServerUrl = NormalizeHttpServerUrl(portable.ServerUrl);
                portable.Token = portableToken;
                SaveConfig(portable);
                if (!string.IsNullOrWhiteSpace(portableToken))
                {
                    // Wipe plaintext token from the extracted folder once safely imported into DPAPI storage.
                    WipePortableToken(portablePath, portable);
                }
                return;
            }

            // A ZIP downloaded after Rotate Token carries a new token while the old one is still saved here. Switch
            // to it only once the server confirms it works, so starting an older ZIP folder can never bring back a
            // token that was switched off. The other saved settings stay as they are.
            if (string.IsNullOrWhiteSpace(portableToken)) return;
            var savedToken = (current.Token ?? "").Trim();
            if (string.Equals(portableToken, savedToken, StringComparison.Ordinal))
            {
                WipePortableToken(portablePath, portable); // already saved, so no plain-text copy needs to stay here
                return;
            }

            var serverUrl = NormalizeHttpServerUrl(string.IsNullOrWhiteSpace(portable.ServerUrl) ? current.ServerUrl : portable.ServerUrl);
            switch (CheckTokenWithServer(serverUrl, portableToken))
            {
                case true:
                    current.Token = portableToken;
                    SaveConfig(current);
                    WipePortableToken(portablePath, portable);
                    break;
                case false:
                    WipePortableToken(portablePath, portable); // switched off or unknown: never try it again
                    break;
                default:
                    break; // server not reachable: keep both and try again at the next start
            }
        }
        catch { }
    }

    private static void WipePortableToken(string portablePath, SyncConfig portable)
    {
        try
        {
            portable.Token = "";
            JsonHelper.WriteToFile(portablePath, portable);
        }
        catch { }
    }

    /// <summary>
    /// Asks the server whether an upload token works: true when it does, false when the server rejects it,
    /// null when that could not be found out (no connection, no HTTPS, a server error).
    /// </summary>
    internal static bool? CheckTokenWithServer(string? serverUrl, string token)
    {
        var baseUrl = (string.IsNullOrWhiteSpace(serverUrl) ? "https://satyr.page" : serverUrl!.Trim()).TrimEnd('/');
        if (!IsSafeServerForToken(baseUrl)) return null;
        try
        {
            // On a pool thread, so waiting here cannot deadlock on the window's synchronization context.
            return Task.Run(async () =>
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.UserAgent.ParseAdd(AarSyncEngine.UserAgent);
                using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/api/aar/token/verify");
                request.Headers.TryAddWithoutValidation("X-Satyr-Token", token.Trim());
                using var response = await client.SendAsync(request).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return (bool?)true;
                return response.StatusCode == HttpStatusCode.Unauthorized ? false : (bool?)null;
            }).GetAwaiter().GetResult();
        }
        catch
        {
            return null;
        }
    }

    public SyncConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var loaded = JsonHelper.Deserialize<SyncConfig>(File.ReadAllText(ConfigPath, Encoding.UTF8));
                if (loaded is not null)
                {
                    loaded.ServerUrl = NormalizeHttpServerUrl(loaded.ServerUrl);
                    loaded.Token = UnprotectToken(loaded.Token);
                    return loaded;
                }
            }
        }
        catch { }

        var fresh = new SyncConfig();
        SaveConfig(fresh);
        return fresh;
    }

    public void SaveConfig(SyncConfig config)
    {
        config.ServerUrl = NormalizeHttpServerUrl(config.ServerUrl);
        var plainToken = UnprotectToken(config.Token);
        config.Token = plainToken;
        var toStore = new SyncConfig
        {
            ServerUrl = config.ServerUrl,
            Token = ProtectToken(plainToken),
            WatchHtmlSaved = config.WatchHtmlSaved,
            ShowNotifications = config.ShowNotifications,
            MinimizedHintShown = config.MinimizedHintShown
        };
        JsonHelper.WriteToFile(ConfigPath, toStore);
    }

    internal static string ProtectToken(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return "";
        var trimmed = rawToken!.Trim();
        if (trimmed.StartsWith("dpapi:", StringComparison.Ordinal)) return trimmed;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(trimmed);
            var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            return "dpapi:" + Convert.ToBase64String(encrypted);
        }
        catch
        {
            return trimmed;
        }
    }

    internal static string UnprotectToken(string? storedToken)
    {
        if (string.IsNullOrWhiteSpace(storedToken)) return "";
        var trimmed = storedToken!.Trim();
        if (!trimmed.StartsWith("dpapi:", StringComparison.Ordinal)) return trimmed;
        try
        {
            var encrypted = Convert.FromBase64String(trimmed.Substring(6));
            var decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(decrypted).Trim();
        }
        catch
        {
            return "";
        }
    }

    internal static bool IsSafeServerForToken(string? serverUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || !Uri.TryCreate(serverUrl!.Trim(), UriKind.Absolute, out var uri) || uri is null)
        {
            return false;
        }
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
               (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal));
    }

    public (HashSet<string> SyncedIds, int TotalUploaded) LoadState() =>
        WithStateLock(() =>
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var total = 0;
            var migratedOversizedHtml = false;
            try
            {
                if (File.Exists(StatePath))
                {
                    var parsed = JsonHelper.Deserialize<SyncStateFile>(File.ReadAllText(StatePath, Encoding.UTF8));
                    if (parsed is not null)
                    {
                        total = Math.Max(0, parsed.TotalUploaded);
                        var needsV2Upgrade = parsed.Version < SyncStateFile.CurrentVersion;
                        if (parsed.SyncedIds is not null)
                        {
                            foreach (var raw in parsed.SyncedIds)
                            {
                                if (string.IsNullOrWhiteSpace(raw)) continue;
                                var id = raw.Trim().ToLowerInvariant();
                                // One-time v2 upgrade: re-evaluate >100 MB .html files that v1 skipped before local HTML unwrapping existed.
                                if (needsV2Upgrade && IsOversizedHtmlFallbackKey(id))
                                {
                                    migratedOversizedHtml = true;
                                    continue;
                                }
                                set.Add(id);
                            }
                        }
                        foreach (var entry in parsed.RetryLater ?? new List<RetryLaterEntry>())
                        {
                            // Entries a week past their retry time belong to recordings that are gone: drop them.
                            if (string.IsNullOrWhiteSpace(entry?.Key) ||
                                !DateTime.TryParse(entry!.RetryAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var retryAt) ||
                                retryAt.ToUniversalTime() < DateTime.UtcNow - TimeSpan.FromDays(7))
                            {
                                continue;
                            }
                            RetryAfterUtc[entry.Key.Trim().ToLowerInvariant()] = retryAt.ToUniversalTime();
                        }
                        if (needsV2Upgrade && migratedOversizedHtml)
                        {
                            SaveStateUnlocked(set, total);
                        }
                    }
                }
            }
            catch { }
            return (set, total);
        });

    private static bool IsOversizedHtmlFallbackKey(string id)
    {
        if (!id.StartsWith("file:", StringComparison.Ordinal)) return false;
        var lastColon = id.LastIndexOf(':');
        if (lastColon <= 5 || lastColon >= id.Length - 1) return false;
        var pathPart = id.Substring(5, lastColon - 5);
        if (!pathPart.EndsWith(".html", StringComparison.Ordinal) && !pathPart.EndsWith(".htm", StringComparison.Ordinal))
        {
            return false;
        }
        return long.TryParse(id.Substring(lastColon + 1), out var len) && len > 100_000_000L;
    }

    public void SaveState(HashSet<string> syncedIds, int totalUploaded) =>
        WithStateLock(() =>
        {
            SaveStateUnlocked(syncedIds, totalUploaded);
            return 0;
        });

    private void SaveStateUnlocked(HashSet<string> syncedIds, int totalUploaded)
    {
        var dto = new SyncStateFile
        {
            Version = SyncStateFile.CurrentVersion,
            UpdatedAt = DateTimeOffset.UtcNow.ToString("o"),
            TotalUploaded = totalUploaded,
            SyncedIds = syncedIds.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            RetryLater = RetryAfterUtc
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new RetryLaterEntry { Key = kv.Key, RetryAt = kv.Value.ToString("o", CultureInfo.InvariantCulture) })
                .ToList()
        };
        JsonHelper.WriteToFile(StatePath, dto);
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: false);
            var val = key?.GetValue(RunRegistryValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
            if (key is null) return false;
            if (enabled)
            {
                var exePath = Application.ExecutablePath;
                key.SetValue(RunRegistryValueName, $"\"{exePath}\" --minimized");
            }
            else
            {
                key.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed class AarSyncEngine : IDisposable
{
    internal const string UserAgent = "SatyrAarSync/2.0";

    // Never take an exclusive lock (FileShare.None) on any Bellum or Astarte file.
    private const FileShare NonLockingReadShare = FileShare.ReadWrite | FileShare.Delete;
    private static readonly TimeSpan QuietWriteDelay = TimeSpan.FromSeconds(8);
    private static readonly byte[] HtmlMarkerBytes = Encoding.ASCII.GetBytes("data-after-action-recording=\"");

    private static readonly Regex GuidRegex = new Regex(
        @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.Compiled);

    private static readonly Regex ReplayHeaderScriptRegex = new Regex(
        @"<script[^>]*id\s*=\s*""after-action-replay""[^>]*>(\{.*?\})</script>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex ReplayMapNameRegex = new Regex(
        @"""map""\s*:\s*""([A-Za-z0-9][A-Za-z0-9 _-]{0,47})""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ReplayLevelVersionRegex = new Regex(
        @"""level""\s*:\s*\{[^}]*""version""\s*:\s*""([0-9a-fA-F]{6,32})""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed class HtmlRecordingSlice
    {
        public string RecordingName { get; set; } = "";
        public string Guid { get; set; } = "";
        public long ScriptTagStartOffset { get; set; }
        public long Base64StartOffset { get; set; }
        public long Base64EndOffset { get; set; }
        public long ScriptTagEndOffset { get; set; }
    }

    private sealed class MapVersionCandidate
    {
        public string CanonicalKey { get; set; } = "";
        public FileInfo BestSourceFile { get; set; } = null!;
        public List<string> FileMarkerKeys { get; set; } = new List<string>();
    }

    private sealed class HtmlBundleTracker
    {
        public string FallbackKey { get; set; } = "";
        public List<string> SliceGuids { get; } = new List<string>();
    }

    private sealed class UploadWorkItem
    {
        public FileInfo SourceFile { get; set; } = null!;
        public string UploadFileName { get; set; } = "";
        public string Guid { get; set; } = "";
        public string FallbackKey { get; set; } = "";
        public bool IsHtmlSlice { get; set; }
        public long Base64StartOffset { get; set; }
        public long Base64EndOffset { get; set; }
    }

    // A recording the server rejected (too large, or failed to parse) is sent again after this long: a server update
    // may accept it by then. It used to be marked as uploaded for good.
    private static readonly TimeSpan RejectedRetryDelay = TimeSpan.FromDays(1);

    private readonly SyncStorage storage;
    private readonly Action<string> log;
    private readonly Action<string, string> notifyToast;
    private readonly SemaphoreSlim passLock = new SemaphoreSlim(1, 1);
    private readonly HttpClient httpClient;
    private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
    private readonly HashSet<string> watchedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> cachedSyncedIds;

    private SyncConfig config;
    private Action? watcherCallback;
    private volatile bool watcherDirty = true;
    private string lastFolderStamp = "";

    public string MatchesDir { get; }
    public string HtmlDir { get; }
    // Where the Astarte Launcher saves a server's full AAR (.jsonl.gz) when a match is opened there.
    public string ServerAarDir { get; }
    public int SessionUploaded { get; private set; }
    public int SessionSkipped { get; private set; }
    public int CareerUploaded { get; private set; }
    public bool HasPendingRecentFile { get; private set; }

    public AarSyncEngine(
        SyncStorage storage,
        SyncConfig config,
        string? customMatchesDir,
        string? customHtmlDir,
        Action<string> log,
        Action<string, string> notifyToast)
    {
        this.storage = storage;
        this.config = config;
        this.log = log;
        this.notifyToast = notifyToast;

        MatchesDir = string.IsNullOrWhiteSpace(customMatchesDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Project_Bellum", "Saved", "Telemetry", "Matches")
            : customMatchesDir!;
        HtmlDir = customHtmlDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Astarte Industries", "Astarte Launcher", "after-action", "saved");
        ServerAarDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Astarte Industries", "Astarte Launcher", "after-action", "server");

        var (loadedIds, total) = storage.LoadState();
        cachedSyncedIds = loadedIds;
        CareerUploaded = total;

        httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public void UpdateConfig(SyncConfig updated)
    {
        config = updated;
        watcherDirty = true;
        storage.SaveConfig(updated);
    }

    public void StartWatchers(Action onFileActivity)
    {
        StopWatchers();
        watcherCallback = () =>
        {
            watcherDirty = true;
            onFileActivity();
        };
        EnsureWatchersAttached();
    }

    private void EnsureWatchersAttached()
    {
        if (watcherCallback is null) return;
        TryAttachWatcher(MatchesDir, watcherCallback);
        TryAttachWatcher(ServerAarDir, watcherCallback);
        if (config.WatchHtmlSaved && !string.IsNullOrWhiteSpace(HtmlDir))
        {
            TryAttachWatcher(HtmlDir, watcherCallback);
        }
    }

    private void TryAttachWatcher(string folder, Action onFileActivity)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || watchedFolders.Contains(folder)) return;
            var w = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            w.Created += (_, _) => onFileActivity();
            w.Changed += (_, _) => onFileActivity();
            w.Renamed += (_, _) => onFileActivity();
            w.Error += (_, _) => onFileActivity();
            watchers.Add(w);
            watchedFolders.Add(folder);
        }
        catch { }
    }

    public void StopWatchers()
    {
        foreach (var w in watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
        }
        watchers.Clear();
        watchedFolders.Clear();
    }

    public async Task<TokenVerifyResponseDto> VerifyTokenAsync(string serverUrl, string rawToken, CancellationToken ct)
    {
        var baseUrl = (string.IsNullOrWhiteSpace(serverUrl) ? "https://satyr.page" : serverUrl.Trim()).TrimEnd('/');
        if (!SyncStorage.IsSafeServerForToken(baseUrl))
        {
            return new TokenVerifyResponseDto
            {
                Valid = false,
                Error = "HTTPS is required before sending your Personal Upload Token."
            };
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/api/aar/token/verify");
        req.Headers.TryAddWithoutValidation("X-Satyr-Token", rawToken.Trim());
        using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        var dto = JsonHelper.Deserialize<TokenVerifyResponseDto>(body) ?? new TokenVerifyResponseDto();
        if (!resp.IsSuccessStatusCode)
        {
            dto.Valid = false;
            if (string.IsNullOrWhiteSpace(dto.Error))
            {
                dto.Error = $"HTTP {(int)resp.StatusCode} — Invalid or revoked upload token.";
            }
        }
        return dto;
    }

    private bool IsWaitingForRetry(string key) =>
        !string.IsNullOrEmpty(key) && storage.RetryAfterUtc.TryGetValue(key, out var retryAt) && DateTime.UtcNow < retryAt;

    private bool HasDueRetryEntry()
    {
        if (storage.RetryAfterUtc.Count == 0) return false;
        var now = DateTime.UtcNow;
        foreach (var retryAt in storage.RetryAfterUtc.Values)
        {
            if (now >= retryAt) return true;
        }
        return false;
    }

    private void MarkRejected(UploadWorkItem item)
    {
        var retryAt = DateTime.UtcNow + RejectedRetryDelay;
        if (!string.IsNullOrEmpty(item.Guid)) storage.RetryAfterUtc[item.Guid] = retryAt;
        if (!item.IsHtmlSlice) storage.RetryAfterUtc[item.FallbackKey] = retryAt;
    }

    private void ClearRejected(UploadWorkItem item)
    {
        if (!string.IsNullOrEmpty(item.Guid)) storage.RetryAfterUtc.Remove(item.Guid);
        storage.RetryAfterUtc.Remove(item.FallbackKey);
    }

    public async Task<SyncPassResult> RunSyncPassAsync(
        CancellationToken ct,
        bool skipQuietDelay = false,
        bool forceScan = false)
    {
        var result = new SyncPassResult();
        if (!await passLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return result;
        }

        try
        {
            EnsureWatchersAttached();
            var dirs = new List<string> { MatchesDir, ServerAarDir };
            if (config.WatchHtmlSaved && !string.IsNullOrWhiteSpace(HtmlDir))
            {
                dirs.Add(HtmlDir);
            }

            // Eco fast-exit: when idle (no FileSystemWatcher events, no recent file waiting to settle, no due retry,
            // and watched folder file stamps haven't changed), exit immediately with zero file opens or network calls.
            var currentStamp = ComputeDirectoryStamp(dirs);
            if (!forceScan && !watcherDirty && !HasPendingRecentFile && !HasDueRetryEntry() &&
                string.Equals(currentStamp, lastFolderStamp, StringComparison.Ordinal))
            {
                return result;
            }

            watcherDirty = false;
            HasPendingRecentFile = false;

            var baseUrl = (string.IsNullOrWhiteSpace(config.ServerUrl) ? "https://satyr.page" : config.ServerUrl.Trim()).TrimEnd('/');
            var token = (config.Token ?? "").Trim();
            if (!string.IsNullOrEmpty(token) && !SyncStorage.IsSafeServerForToken(baseUrl))
            {
                result.Errors++;
                log("Refusing to send Personal Upload Token over plain HTTP to '" + baseUrl + "'. Use https://.");
                return result;
            }
            var syncedIds = cachedSyncedIds;
            var stateDirty = false;

            var candidates = new List<UploadWorkItem>();
            var htmlBundles = new List<HtmlBundleTracker>();
            var mapCandidates = new Dictionary<string, MapVersionCandidate>(StringComparer.OrdinalIgnoreCase);
            var nowUtc = DateTime.UtcNow;

            foreach (var dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                FileInfo[] files;
                try
                {
                    files = new DirectoryInfo(dir).GetFiles()
                        .Where(f => IsSupportedAarFile(f.Name))
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .ToArray();
                }
                catch
                {
                    continue;
                }

                foreach (var f in files)
                {
                    var lowerName = f.Name.ToLowerInvariant();
                    var isHtml = lowerName.EndsWith(".html", StringComparison.Ordinal) || lowerName.EndsWith(".htm", StringComparison.Ordinal);
                    var fallback = $"file:{f.FullName.ToLowerInvariant()}:{f.Length}";

                    if (!isHtml)
                    {
                        var m = GuidRegex.Match(f.Name);
                        var guid = m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
                        if (!string.IsNullOrEmpty(guid) && syncedIds.Contains(guid)) continue;
                        if (syncedIds.Contains(fallback)) continue;
                        if (IsWaitingForRetry(guid) || IsWaitingForRetry(fallback)) continue;

                        if (!skipQuietDelay && nowUtc - f.LastWriteTimeUtc < QuietWriteDelay)
                        {
                            HasPendingRecentFile = true;
                            continue;
                        }

                        candidates.Add(new UploadWorkItem
                        {
                            SourceFile = f,
                            UploadFileName = f.Name,
                            Guid = guid,
                            FallbackKey = fallback,
                            IsHtmlSlice = false
                        });
                    }
                    else
                    {
                        var needsMatchScan = !syncedIds.Contains(fallback) && !IsWaitingForRetry(fallback);
                        var mapFileMarker = $"maphtml:{f.FullName.ToLowerInvariant()}:{f.Length}";
                        var needsMapScan = !syncedIds.Contains(mapFileMarker);
                        if (!needsMatchScan && !needsMapScan) continue;

                        if (!skipQuietDelay && nowUtc - f.LastWriteTimeUtc < QuietWriteDelay)
                        {
                            HasPendingRecentFile = true;
                            continue;
                        }

                        if (needsMapScan)
                        {
                            var mapVersionKey = TryReadHtmlMapVersionKey(f, out var mapReadFailed);
                            if (mapReadFailed)
                            {
                                HasPendingRecentFile = true;
                            }
                            else if (string.IsNullOrEmpty(mapVersionKey))
                            {
                                if (syncedIds.Add(mapFileMarker)) stateDirty = true;
                            }
                            else
                            {
                                var mapVerDoneKey = "mapver:" + mapVersionKey!.ToLowerInvariant();
                                if (syncedIds.Contains(mapVerDoneKey))
                                {
                                    if (syncedIds.Add(mapFileMarker)) stateDirty = true;
                                }
                                else
                                {
                                    if (!mapCandidates.TryGetValue(mapVersionKey, out var mc))
                                    {
                                        mc = new MapVersionCandidate
                                        {
                                            CanonicalKey = mapVersionKey,
                                            BestSourceFile = f
                                        };
                                        mapCandidates[mapVersionKey] = mc;
                                    }
                                    else if (f.Length < mc.BestSourceFile.Length)
                                    {
                                        mc.BestSourceFile = f;
                                    }
                                    mc.FileMarkerKeys.Add(mapFileMarker);
                                }
                            }
                        }

                        if (!needsMatchScan) continue;

                        // Stream-scan the .html file locally in 64 KB chunks so we discover embedded match GUIDs
                        // without uploading 40-340 MB HTML map wrappers over the network.
                        List<HtmlRecordingSlice> slices;
                        try
                        {
                            slices = ScanHtmlRecordings(f);
                        }
                        catch
                        {
                            HasPendingRecentFile = true;
                            continue;
                        }

                        if (slices.Count == 0)
                        {
                            if (syncedIds.Add(fallback)) stateDirty = true;
                            continue;
                        }

                        var tracker = new HtmlBundleTracker { FallbackKey = fallback };
                        var anyUnsynced = false;
                        DateTime? firstRetryAt = null;
                        foreach (var slice in slices)
                        {
                            if (!string.IsNullOrEmpty(slice.Guid))
                            {
                                tracker.SliceGuids.Add(slice.Guid);
                                if (syncedIds.Contains(slice.Guid))
                                {
                                    continue;
                                }
                                if (IsWaitingForRetry(slice.Guid))
                                {
                                    var sliceRetryAt = storage.RetryAfterUtc[slice.Guid];
                                    if (firstRetryAt is null || sliceRetryAt < firstRetryAt) firstRetryAt = sliceRetryAt;
                                    continue;
                                }
                            }

                            anyUnsynced = true;
                            candidates.Add(new UploadWorkItem
                            {
                                SourceFile = f,
                                UploadFileName = string.IsNullOrWhiteSpace(slice.RecordingName)
                                    ? f.Name + ".jsonl.gz"
                                    : slice.RecordingName,
                                Guid = slice.Guid,
                                FallbackKey = fallback,
                                IsHtmlSlice = true,
                                Base64StartOffset = slice.Base64StartOffset,
                                Base64EndOffset = slice.Base64EndOffset
                            });
                        }

                        if (!anyUnsynced && firstRetryAt is { } htmlRetryAt)
                        {
                            // Only rejected recordings are left: scan this file again when the first of them is due.
                            storage.RetryAfterUtc[fallback] = htmlRetryAt;
                            stateDirty = true;
                        }
                        else if (!anyUnsynced)
                        {
                            if (syncedIds.Add(fallback)) stateDirty = true;
                        }
                        else
                        {
                            htmlBundles.Add(tracker);
                        }
                    }
                }
            }

            if (stateDirty)
            {
                storage.SaveState(syncedIds, CareerUploaded);
                stateDirty = false;
            }

            if (candidates.Count == 0 && mapCandidates.Count == 0)
            {
                if (!HasPendingRecentFile)
                {
                    lastFolderStamp = currentStamp;
                }
                return result;
            }

            // Step 1: Smart batch GUID check so matches already uploaded (including .html recordings!) skip instantly in 0 bytes
            var guidsToCheck = candidates
                .Where(c => !string.IsNullOrEmpty(c.Guid))
                .Select(c => c.Guid)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (var offset = 0; offset < guidsToCheck.Count; offset += 250)
            {
                var chunk = guidsToCheck.Skip(offset).Take(250).ToList();
                try
                {
                    using var checkReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/aar/check");
                    if (!string.IsNullOrEmpty(token))
                    {
                        checkReq.Headers.TryAddWithoutValidation("X-Satyr-Token", token);
                    }
                    checkReq.Content = new StringContent(
                        JsonHelper.Serialize(new BatchCheckRequestDto { MatchIds = chunk }),
                        Encoding.UTF8,
                        "application/json");

                    using var checkResp = await httpClient.SendAsync(checkReq, ct).ConfigureAwait(false);
                    if ((int)checkResp.StatusCode == 401)
                    {
                        result.Unauthorized = true;
                        log("Upload token rejected (401). Generate a new token at " + baseUrl + "/auto-upload");
                        return result;
                    }
                    if (checkResp.IsSuccessStatusCode)
                    {
                        var checkJson = await checkResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var parsed = JsonHelper.Deserialize<BatchCheckResponseDto>(checkJson);
                        if (parsed is not null)
                        {
                            result.AuthenticatedAs = parsed.AuthenticatedAs;
                            if (parsed.Existing is not null)
                            {
                                var newlySkipped = 0;
                                foreach (var ex in parsed.Existing)
                                {
                                    if (!string.IsNullOrWhiteSpace(ex) && syncedIds.Add(ex.Trim().ToLowerInvariant()))
                                    {
                                        newlySkipped++;
                                    }
                                }
                                if (newlySkipped > 0)
                                {
                                    result.SkippedExisting += newlySkipped;
                                    SessionSkipped += newlySkipped;
                                    stateDirty = true;
                                    log($"Skipped {newlySkipped} match(es) already uploaded on Satyr PMC.");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    log("Check warning: " + ex.Message);
                }
            }

            foreach (var bundle in htmlBundles)
            {
                if (bundle.SliceGuids.Count > 0 && bundle.SliceGuids.All(syncedIds.Contains))
                {
                    if (syncedIds.Add(bundle.FallbackKey)) stateDirty = true;
                }
            }
            if (stateDirty)
            {
                storage.SaveState(syncedIds, CareerUploaded);
                stateDirty = false;
            }

            // Step 2: Upload genuinely new AAR files once Bellum finishes writing them
            var hitTransientBackoff = false;
            foreach (var item in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(item.Guid) && syncedIds.Contains(item.Guid)) continue;
                if (!item.IsHtmlSlice && syncedIds.Contains(item.FallbackKey)) continue;

                item.SourceFile.Refresh();
                if (!item.SourceFile.Exists) continue;

                if (!await IsFileQuietAndReadyAsync(item.SourceFile, skipQuietDelay, ct).ConfigureAwait(false))
                {
                    HasPendingRecentFile = true;
                    continue;
                }

                var sourceLengthBefore = item.SourceFile.Length;
                var sourceWriteTicksBefore = item.SourceFile.LastWriteTimeUtc.Ticks;
                string uploadPath = item.SourceFile.FullName;
                string? tempExtractedGzPath = null;

                try
                {
                    if (item.IsHtmlSlice)
                    {
                        tempExtractedGzPath = Path.Combine(Path.GetTempPath(), $"satyr-sync-{Guid.NewGuid():N}.jsonl.gz");
                        ExtractHtmlRecordingToTempGzip(item.SourceFile, item.Base64StartOffset, item.Base64EndOffset, tempExtractedGzPath);
                        uploadPath = tempExtractedGzPath;
                    }

                    var uploadInfo = new FileInfo(uploadPath);
                    if (!uploadInfo.Exists || uploadInfo.Length < 16)
                    {
                        continue;
                    }

                    if (uploadInfo.Length > 100L * 1024 * 1024)
                    {
                        MarkRejected(item);
                        storage.SaveState(syncedIds, CareerUploaded);
                        result.Errors++;
                        log($"Skipped {item.UploadFileName}: compressed recording exceeds the 100 MiB server limit. Will try again in 24 hours.");
                        continue;
                    }

                    using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/aar/upload");
                    if (!string.IsNullOrEmpty(token))
                    {
                        req.Headers.TryAddWithoutValidation("X-Satyr-Token", token);
                    }

                    using var mp = new MultipartFormDataContent();
                    using var fs = new FileStream(uploadPath, FileMode.Open, FileAccess.Read, NonLockingReadShare, 64 * 1024);
                    var sc = new StreamContent(fs);
                    sc.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    mp.Add(sc, "file", item.UploadFileName);
                    req.Content = mp;

                    using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
                    var code = (int)resp.StatusCode;
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                    if (code == 201 || code == 200)
                    {
                        var dto = JsonHelper.Deserialize<UploadResponseDto>(body);
                        var matchId = (!string.IsNullOrWhiteSpace(dto?.MatchId) ? dto!.MatchId!
                            : !string.IsNullOrWhiteSpace(dto?.AarId) ? dto!.AarId!
                            : item.Guid).ToLowerInvariant();

                        if (!string.IsNullOrEmpty(matchId)) syncedIds.Add(matchId);
                        if (!string.IsNullOrEmpty(item.Guid)) syncedIds.Add(item.Guid);
                        if (!item.IsHtmlSlice) syncedIds.Add(item.FallbackKey);
                        ClearRejected(item);

                        result.Uploaded++;
                        result.LastUploadedMatchId = matchId;
                        result.AuthenticatedAs = dto?.AuthenticatedAs ?? result.AuthenticatedAs;
                        SessionUploaded++;
                        CareerUploaded++;
                        storage.SaveState(syncedIds, CareerUploaded);

                        var mapLabel = !string.IsNullOrWhiteSpace(dto?.Map) ? dto!.Map! : "Bellum Match";
                        var playersCount = dto?.Players > 0 ? dto.Players : (dto?.UpdatedPlayers ?? 0);
                        var summaryLine = playersCount > 0
                            ? $"Uploaded {mapLabel} ({playersCount} players) — {item.UploadFileName}"
                            : $"Uploaded {item.UploadFileName}";
                        log(summaryLine);

                        if (config.ShowNotifications)
                        {
                            notifyToast("Match Uploaded to Satyr PMC",
                                playersCount > 0 ? $"{mapLabel} · Updated {playersCount} players" : item.UploadFileName);
                        }

                        // Attach raw .jsonl.gz archive (including unwrapped .html recordings!) for Google Drive backup
                        var lowerUpload = item.UploadFileName.ToLowerInvariant();
                        if (!string.IsNullOrEmpty(matchId) && (lowerUpload.EndsWith(".jsonl.gz") || lowerUpload.EndsWith(".jsonl")))
                        {
                            await TryUploadRawArchiveAsync(baseUrl, token, matchId, uploadPath, item.UploadFileName, ct).ConfigureAwait(false);
                        }

                        await Task.Delay(350, ct).ConfigureAwait(false);
                    }
                    else if (code == 409)
                    {
                        if (!string.IsNullOrEmpty(item.Guid)) syncedIds.Add(item.Guid);
                        if (!item.IsHtmlSlice) syncedIds.Add(item.FallbackKey);
                        ClearRejected(item);
                        result.SkippedExisting++;
                        SessionSkipped++;
                        storage.SaveState(syncedIds, CareerUploaded);
                        log($"Already on server: {item.UploadFileName}");
                    }
                    else if (code == 401)
                    {
                        result.Unauthorized = true;
                        hitTransientBackoff = true;
                        log("Upload token rejected (401). Please update or clear your token.");
                        break;
                    }
                    else if (code == 413 || code == 400 || code == 422)
                    {
                        item.SourceFile.Refresh();
                        if (item.SourceFile.Exists &&
                            (item.SourceFile.Length != sourceLengthBefore ||
                             item.SourceFile.LastWriteTimeUtc.Ticks != sourceWriteTicksBefore))
                        {
                            // Bellum or Astarte Launcher flushed more bytes while we uploaded: retry in ~8.5s rather than waiting 24 hours.
                            HasPendingRecentFile = true;
                            log($"Recording {item.UploadFileName} was still being written; will retry automatically.");
                            continue;
                        }

                        MarkRejected(item);
                        storage.SaveState(syncedIds, CareerUploaded);
                        result.Errors++;
                        var dto = JsonHelper.Deserialize<UploadResponseDto>(body);
                        var reason = code == 413
                            ? "file too large for the server (HTTP 413)"
                            : (dto?.Error ?? dto?.Message ?? $"rejected by server (HTTP {code})");
                        log($"Skipped {item.UploadFileName}: {reason}. Will try again in 24 hours.");
                    }
                    else if (code == 429 || code == 503)
                    {
                        hitTransientBackoff = true;
                        log($"Server busy / rate limit (HTTP {code}). Will retry automatically.");
                        break;
                    }
                    else
                    {
                        hitTransientBackoff = true;
                        result.Errors++;
                        var dto = JsonHelper.Deserialize<UploadResponseDto>(body);
                        var err = dto?.Error ?? dto?.Message ?? $"HTTP {code}";
                        log($"Could not upload {item.UploadFileName}: {err}");
                    }
                }
                catch (Exception ex)
                {
                    hitTransientBackoff = true;
                    result.Errors++;
                    log($"Upload failed for {item.UploadFileName}: {ex.Message}");
                }
                finally
                {
                    if (tempExtractedGzPath is not null)
                    {
                        try { if (File.Exists(tempExtractedGzPath)) File.Delete(tempExtractedGzPath); } catch { }
                    }
                }
            }

            foreach (var bundle in htmlBundles)
            {
                if (bundle.SliceGuids.Count > 0 && bundle.SliceGuids.All(syncedIds.Contains))
                {
                    if (syncedIds.Add(bundle.FallbackKey)) stateDirty = true;
                }
            }
            if (stateDirty)
            {
                storage.SaveState(syncedIds, CareerUploaded);
                stateDirty = false;
            }

            // Step 3: Archive any new (Map + level.version) templates once to Google Drive Maps/
            if (mapCandidates.Count > 0 && !string.IsNullOrEmpty(token) && !hitTransientBackoff && !result.Unauthorized)
            {
                var mapBackoff = await SyncMissingMapVersionsAsync(
                    baseUrl,
                    token,
                    mapCandidates,
                    syncedIds,
                    result,
                    skipQuietDelay,
                    ct).ConfigureAwait(false);
                if (mapBackoff)
                {
                    hitTransientBackoff = true;
                }
            }

            if (!HasPendingRecentFile && !hitTransientBackoff)
            {
                lastFolderStamp = ComputeDirectoryStamp(dirs);
            }

            return result;
        }
        finally
        {
            passLock.Release();
        }
    }

    private static string ComputeDirectoryStamp(List<string> dirs)
    {
        var sb = new StringBuilder();
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                var info = new DirectoryInfo(dir);
                var count = 0;
                long maxTicks = info.LastWriteTimeUtc.Ticks;
                long totalBytes = 0;
                foreach (var f in info.EnumerateFiles())
                {
                    if (!IsSupportedAarFile(f.Name)) continue;
                    count++;
                    totalBytes += f.Length;
                    var ticks = f.LastWriteTimeUtc.Ticks;
                    if (ticks > maxTicks) maxTicks = ticks;
                }
                sb.Append(dir).Append('|').Append(count).Append('|').Append(totalBytes).Append('|').Append(maxTicks).Append(';');
            }
            catch { }
        }
        return sb.ToString();
    }

    private static List<HtmlRecordingSlice> ScanHtmlRecordings(FileInfo htmlFile)
    {
        var results = new List<HtmlRecordingSlice>();
        using var fs = new FileStream(htmlFile.FullName, FileMode.Open, FileAccess.Read, NonLockingReadShare, 64 * 1024);
        var buf = new byte[64 * 1024];
        long bufFileOffset = 0;
        var available = 0;
        var pos = 0;
        var eof = false;

        void Ensure(int minBytes)
        {
            if (pos > 0)
            {
                var rem = available - pos;
                if (rem > 0) Buffer.BlockCopy(buf, pos, buf, 0, rem);
                bufFileOffset += pos;
                available = rem;
                pos = 0;
            }
            while (!eof && available < minBytes && available < buf.Length)
            {
                var n = fs.Read(buf, available, buf.Length - available);
                if (n <= 0)
                {
                    eof = true;
                    break;
                }
                available += n;
            }
        }

        var markerLen = HtmlMarkerBytes.Length;
        while (true)
        {
            Ensure(4096);
            if (available - pos < markerLen) break;

            var matchIdx = FindMarkerIgnoreCase(buf, pos, available - pos);
            if (matchIdx < 0)
            {
                if (eof) break;
                // Keep 128 bytes of lookbehind so both split markers and the opening '<script ...' stay in buffer.
                pos = Math.Max(pos, available - 128);
                continue;
            }

            var scriptOpenIdx = matchIdx;
            for (var k = matchIdx - 1; k >= 0; k--)
            {
                if (buf[k] == (byte)'<')
                {
                    scriptOpenIdx = k;
                    break;
                }
            }
            var scriptTagStart = bufFileOffset + scriptOpenIdx;

            pos = matchIdx + markerLen;
            Ensure(2048);

            var quoteIdx = Array.IndexOf(buf, (byte)'"', pos, available - pos);
            if (quoteIdx < 0)
            {
                if (eof) break;
                continue;
            }

            var recName = Encoding.UTF8.GetString(buf, pos, quoteIdx - pos);
            pos = quoteIdx + 1;

            var foundTagClose = false;
            while (true)
            {
                if (pos >= available)
                {
                    if (eof) break;
                    Ensure(2048);
                    if (pos >= available) break;
                }
                var gtIdx = Array.IndexOf(buf, (byte)'>', pos, available - pos);
                if (gtIdx >= 0)
                {
                    pos = gtIdx + 1;
                    foundTagClose = true;
                    break;
                }
                pos = available;
            }
            if (!foundTagClose) break;

            var base64Start = bufFileOffset + pos;
            long base64End = fs.Length;

            while (true)
            {
                if (pos >= available)
                {
                    if (eof)
                    {
                        base64End = bufFileOffset + available;
                        break;
                    }
                    bufFileOffset += available;
                    pos = 0;
                    available = fs.Read(buf, 0, buf.Length);
                    if (available <= 0)
                    {
                        available = 0;
                        eof = true;
                        base64End = bufFileOffset;
                        break;
                    }
                }

                var ltIdx = Array.IndexOf(buf, (byte)'<', pos, available - pos);
                if (ltIdx >= 0)
                {
                    base64End = bufFileOffset + ltIdx;
                    pos = ltIdx + 1;
                    break;
                }
                pos = available;
            }

            var scriptTagEnd = base64End;
            while (true)
            {
                if (pos >= available)
                {
                    if (eof)
                    {
                        scriptTagEnd = bufFileOffset + available;
                        break;
                    }
                    Ensure(256);
                    if (pos >= available)
                    {
                        scriptTagEnd = bufFileOffset + available;
                        break;
                    }
                }
                var closeGtIdx = Array.IndexOf(buf, (byte)'>', pos, available - pos);
                if (closeGtIdx >= 0)
                {
                    pos = closeGtIdx + 1;
                    scriptTagEnd = bufFileOffset + pos;
                    break;
                }
                pos = available;
            }

            if (base64End > base64Start)
            {
                var gm = GuidRegex.Match(recName);
                var guid = gm.Success ? gm.Groups[1].Value.ToLowerInvariant() : "";
                results.Add(new HtmlRecordingSlice
                {
                    RecordingName = recName,
                    Guid = guid,
                    ScriptTagStartOffset = scriptTagStart,
                    Base64StartOffset = base64Start,
                    Base64EndOffset = base64End,
                    ScriptTagEndOffset = scriptTagEnd
                });
            }
        }

        return results;
    }

    private static string? TryReadHtmlMapVersionKey(FileInfo htmlFile, out bool readFailed)
    {
        readFailed = false;
        try
        {
            using var fs = new FileStream(htmlFile.FullName, FileMode.Open, FileAccess.Read, NonLockingReadShare, 16 * 1024);
            var head = new byte[16 * 1024];
            var total = 0;
            while (total < head.Length)
            {
                var n = fs.Read(head, total, head.Length - total);
                if (n <= 0) break;
                total += n;
            }
            if (total <= 0) return null;

            var text = Encoding.UTF8.GetString(head, 0, total);
            var scriptMatch = ReplayHeaderScriptRegex.Match(text);
            if (!scriptMatch.Success) return null;

            var json = scriptMatch.Groups[1].Value;
            var mapMatch = ReplayMapNameRegex.Match(json);
            var verMatch = ReplayLevelVersionRegex.Match(json);
            if (!mapMatch.Success || !verMatch.Success) return null;

            var cleanMap = Regex.Replace(mapMatch.Groups[1].Value.Trim(), @"[^A-Za-z0-9-]+", "-").Trim('-');
            var cleanVer = verMatch.Groups[1].Value.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(cleanMap) || string.IsNullOrEmpty(cleanVer)) return null;

            return $"{cleanMap}_{cleanVer}";
        }
        catch (IOException)
        {
            readFailed = true;
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            readFailed = true;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static void CreateMapTemplateGzip(FileInfo htmlFile, List<HtmlRecordingSlice> slices, string destGzPath)
    {
        using var src = new FileStream(htmlFile.FullName, FileMode.Open, FileAccess.Read, NonLockingReadShare, 64 * 1024);
        using var dst = new FileStream(destGzPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
        using var gz = new GZipStream(dst, CompressionLevel.Fastest);

        var ordered = slices
            .OrderBy(s => s.ScriptTagStartOffset)
            .ToList();

        var buf = new byte[64 * 1024];
        long cursor = 0;
        foreach (var slice in ordered)
        {
            if (slice.ScriptTagStartOffset > cursor)
            {
                CopyRange(src, gz, cursor, slice.ScriptTagStartOffset - cursor, buf);
            }
            if (slice.ScriptTagEndOffset > cursor)
            {
                cursor = slice.ScriptTagEndOffset;
            }
        }

        var totalLen = src.Length;
        if (totalLen > cursor)
        {
            CopyRange(src, gz, cursor, totalLen - cursor, buf);
        }
    }

    private static void CopyRange(FileStream src, Stream dst, long offset, long count, byte[] buf)
    {
        src.Seek(offset, SeekOrigin.Begin);
        var rem = count;
        while (rem > 0)
        {
            var toRead = (int)Math.Min(buf.Length, rem);
            var n = src.Read(buf, 0, toRead);
            if (n <= 0) break;
            dst.Write(buf, 0, n);
            rem -= n;
        }
    }

    private async Task<bool> SyncMissingMapVersionsAsync(
        string baseUrl,
        string token,
        Dictionary<string, MapVersionCandidate> mapCandidates,
        HashSet<string> syncedIds,
        SyncPassResult result,
        bool skipQuietDelay,
        CancellationToken ct)
    {
        var keys = mapCandidates.Values.Select(c => c.CanonicalKey).ToList();
        var missingOnServer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int checkBatchSize = 100;

        try
        {
            for (var offset = 0; offset < keys.Count; offset += checkBatchSize)
            {
                var batch = keys.Skip(offset).Take(checkBatchSize).ToList();
                using var checkReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/telemetry/maps/check");
                if (!string.IsNullOrEmpty(token))
                {
                    checkReq.Headers.TryAddWithoutValidation("X-Satyr-Token", token);
                }
                checkReq.Content = new StringContent(
                    JsonHelper.Serialize(new BatchMapCheckRequestDto { MapKeys = batch }),
                    Encoding.UTF8,
                    "application/json");

                using var checkResp = await httpClient.SendAsync(checkReq, ct).ConfigureAwait(false);
                if ((int)checkResp.StatusCode == 401)
                {
                    result.Unauthorized = true;
                    return true;
                }
                if (!checkResp.IsSuccessStatusCode)
                {
                    return true;
                }

                var checkJson = await checkResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var parsed = JsonHelper.Deserialize<BatchMapCheckResponseDto>(checkJson);
                if (parsed is null || !parsed.GoogleDriveEnabled)
                {
                    // Archive disabled server-side: leave everything pending so it uploads once Drive is enabled.
                    return false;
                }

                var stateChanged = false;
                if (parsed.Existing is not null)
                {
                    foreach (var ex in parsed.Existing)
                    {
                        if (string.IsNullOrWhiteSpace(ex)) continue;
                        var clean = ex.Trim();
                        if (syncedIds.Add("mapver:" + clean.ToLowerInvariant())) stateChanged = true;
                        if (mapCandidates.TryGetValue(clean, out var cand))
                        {
                            foreach (var mk in cand.FileMarkerKeys)
                            {
                                if (syncedIds.Add(mk)) stateChanged = true;
                            }
                        }
                    }
                }
                if (stateChanged)
                {
                    storage.SaveState(syncedIds, CareerUploaded);
                }

                foreach (var m in parsed.Missing ?? new List<string>())
                {
                    missingOnServer.Add(m);
                }
            }
        }
        catch
        {
            return true;
        }

        if (missingOnServer.Count == 0)
        {
            return false;
        }

        var hitBackoff = false;
        foreach (var cand in mapCandidates.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (!missingOnServer.Contains(cand.CanonicalKey)) continue;

            cand.BestSourceFile.Refresh();
            if (!cand.BestSourceFile.Exists) continue;
            if (!await IsFileQuietAndReadyAsync(cand.BestSourceFile, skipQuietDelay, ct).ConfigureAwait(false))
            {
                HasPendingRecentFile = true;
                continue;
            }

            string? tempMapGz = null;
            var bestFileMarker = $"maphtml:{cand.BestSourceFile.FullName.ToLowerInvariant()}:{cand.BestSourceFile.Length}";
            try
            {
                var slices = ScanHtmlRecordings(cand.BestSourceFile);
                tempMapGz = Path.Combine(Path.GetTempPath(), $"satyr-map-{Guid.NewGuid():N}.html.gz");
                CreateMapTemplateGzip(cand.BestSourceFile, slices, tempMapGz);

                var gzInfo = new FileInfo(tempMapGz);
                if (!gzInfo.Exists || gzInfo.Length < 32) continue;
                if (gzInfo.Length > 100L * 1024 * 1024)
                {
                    syncedIds.Add(bestFileMarker);
                    storage.SaveState(syncedIds, CareerUploaded);
                    continue;
                }

                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{baseUrl}/api/telemetry/maps/{Uri.EscapeDataString(cand.CanonicalKey)}");
                if (!string.IsNullOrEmpty(token))
                {
                    req.Headers.TryAddWithoutValidation("X-Satyr-Token", token);
                }
                using var mp = new MultipartFormDataContent();
                using var fs = new FileStream(tempMapGz, FileMode.Open, FileAccess.Read, NonLockingReadShare, 64 * 1024);
                var sc = new StreamContent(fs);
                sc.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
                mp.Add(sc, "map", cand.CanonicalKey + ".html.gz");
                req.Content = mp;

                using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
                var code = (int)resp.StatusCode;
                if (code == 200 || code == 201)
                {
                    syncedIds.Add("mapver:" + cand.CanonicalKey.ToLowerInvariant());
                    foreach (var mk in cand.FileMarkerKeys) syncedIds.Add(mk);
                    storage.SaveState(syncedIds, CareerUploaded);
                    result.MapVersionsUploaded++;
                    log($"Archived Bellum map version {cand.CanonicalKey} to Satyr PMC.");
                    await Task.Delay(350, ct).ConfigureAwait(false);
                }
                else if (code == 400 || code == 413 || code == 422)
                {
                    // Only this source file is rejected; another copy of the same map version may still be valid.
                    syncedIds.Add(bestFileMarker);
                    storage.SaveState(syncedIds, CareerUploaded);
                }
                else if (code == 401)
                {
                    result.Unauthorized = true;
                    hitBackoff = true;
                    break;
                }
                else if (code == 429 || code == 503)
                {
                    hitBackoff = true;
                    log($"Map archive paused (HTTP {code}). Will retry automatically.");
                    break;
                }
                else
                {
                    hitBackoff = true;
                }
            }
            catch
            {
                hitBackoff = true;
            }
            finally
            {
                if (tempMapGz is not null)
                {
                    try { if (File.Exists(tempMapGz)) File.Delete(tempMapGz); } catch { }
                }
            }
        }

        return hitBackoff;
    }

    private static int FindMarkerIgnoreCase(byte[] buf, int start, int length)
    {
        var markerLen = HtmlMarkerBytes.Length;
        var limit = start + length - markerLen;
        for (var i = start; i <= limit; i++)
        {
            if ((buf[i] | 0x20) != 'd') continue;
            var matched = true;
            for (var j = 1; j < markerLen; j++)
            {
                var a = buf[i + j];
                var b = HtmlMarkerBytes[j];
                if (a != b && (a | 0x20) != b)
                {
                    matched = false;
                    break;
                }
            }
            if (matched) return i;
        }
        return -1;
    }

    private static void ExtractHtmlRecordingToTempGzip(
        FileInfo htmlFile,
        long base64StartOffset,
        long base64EndOffset,
        string destGzPath)
    {
        var rawTempPath = destGzPath + ".raw";
        try
        {
            using (var src = new FileStream(htmlFile.FullName, FileMode.Open, FileAccess.Read, NonLockingReadShare, 64 * 1024))
            using (var rawOut = new FileStream(rawTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
            using (var transform = new FromBase64Transform(FromBase64TransformMode.IgnoreWhiteSpaces))
            {
                src.Seek(base64StartOffset, SeekOrigin.Begin);
                var readBuf = new byte[64 * 1024];
                var b64Quartets = new byte[48 * 1024]; // 49,152 (exact multiple of 4)
                var decodedBuf = new byte[36 * 1024];  // 36,864
                var b64Len = 0;
                var remaining = base64EndOffset - base64StartOffset;

                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(readBuf.Length, remaining);
                    var n = src.Read(readBuf, 0, toRead);
                    if (n <= 0) break;
                    remaining -= n;

                    for (var i = 0; i < n; i++)
                    {
                        var b = readBuf[i];
                        if (b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n')
                        {
                            continue;
                        }
                        if (b == (byte)'<')
                        {
                            remaining = 0;
                            break;
                        }
                        if (b64Len == b64Quartets.Length)
                        {
                            var written = transform.TransformBlock(b64Quartets, 0, b64Len, decodedBuf, 0);
                            if (written > 0)
                            {
                                rawOut.Write(decodedBuf, 0, written);
                            }
                            b64Len = 0;
                        }
                        b64Quartets[b64Len++] = b;
                    }
                }

                if (b64Len > 0)
                {
                    var finalBytes = transform.TransformFinalBlock(b64Quartets, 0, b64Len);
                    if (finalBytes.Length > 0)
                    {
                        rawOut.Write(finalBytes, 0, finalBytes.Length);
                    }
                }
            }

            var isGzip = false;
            using (var checkFs = new FileStream(rawTempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var b0 = checkFs.ReadByte();
                var b1 = checkFs.ReadByte();
                isGzip = b0 == 0x1F && b1 == 0x8B;
            }

            if (isGzip)
            {
                if (File.Exists(destGzPath)) File.Delete(destGzPath);
                File.Move(rawTempPath, destGzPath);
            }
            else
            {
                using (var plainIn = new FileStream(rawTempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024))
                using (var gzOutFile = new FileStream(destGzPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
                using (var gz = new GZipStream(gzOutFile, CompressionMode.Compress))
                {
                    plainIn.CopyTo(gz);
                }
            }
        }
        finally
        {
            try { if (File.Exists(rawTempPath)) File.Delete(rawTempPath); } catch { }
        }
    }

    private async Task TryUploadRawArchiveAsync(string baseUrl, string token, string matchId, string filePath, string uploadFileName, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/telemetry/matches/{Uri.EscapeDataString(matchId)}/raw");
            if (!string.IsNullOrEmpty(token))
            {
                req.Headers.TryAddWithoutValidation("X-Satyr-Token", token);
            }
            using var mp = new MultipartFormDataContent();
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, NonLockingReadShare, 64 * 1024);
            mp.Add(new StreamContent(fs), "raw", uploadFileName);
            req.Content = mp;
            using var _ = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private static bool IsSupportedAarFile(string name)
    {
        var n = name.ToLowerInvariant();
        return n.EndsWith(".jsonl.gz") || n.EndsWith(".jsonl") || n.EndsWith(".html") || n.EndsWith(".htm") || n.EndsWith(".aar");
    }

    private static async Task<bool> IsFileQuietAndReadyAsync(FileInfo file, bool skipQuietDelay, CancellationToken ct)
    {
        try
        {
            file.Refresh();
            if (!file.Exists || file.Length < 32) return false;
            if (!skipQuietDelay && DateTime.UtcNow - file.LastWriteTimeUtc < QuietWriteDelay)
            {
                return false;
            }
            var size1 = file.Length;
            using (new FileStream(file.FullName, FileMode.Open, FileAccess.Read, NonLockingReadShare)) { }
            await Task.Delay(250, ct).ConfigureAwait(false);
            file.Refresh();
            return file.Exists && file.Length == size1;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        StopWatchers();
        httpClient.Dispose();
        passLock.Dispose();
    }
}

internal sealed class MainSyncForm : Form
{
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    private static readonly Color BgDark = Color.FromArgb(18, 17, 15);
    private static readonly Color CardDark = Color.FromArgb(28, 26, 23);
    private static readonly Color BorderGold = Color.FromArgb(110, 92, 52);
    private static readonly Color SatyrGold = Color.FromArgb(220, 187, 112);
    private static readonly Color TextPrimary = Color.FromArgb(242, 238, 228);
    private static readonly Color TextMuted = Color.FromArgb(172, 165, 150);

    private readonly SyncStorage storage;
    private readonly SyncConfig config;
    private readonly AarSyncEngine engine;
    private readonly NotifyIcon trayIcon;
    private readonly Icon appIcon;
    private readonly IntPtr rawIconHandle;
    private readonly System.Windows.Forms.Timer pollTimer;
    private readonly System.Windows.Forms.Timer debounceTimer;
    private readonly CancellationTokenSource cts = new CancellationTokenSource();
    private readonly bool startMinimized;

    private readonly Label statusBadgeLabel;
    private readonly Label statsSummaryLabel;
    private readonly TextBox tokenTextBox;
    private readonly Label tokenStatusLabel;
    private readonly CheckBox autoStartCheck;
    private readonly CheckBox notifyCheck;
    private readonly CheckBox watchHtmlCheck;
    private readonly ListBox logListBox;
    private readonly Button syncNowButton;
    private bool allowExit;
    private bool backgroundSyncStarted;
    private bool tokenRejectedNoticeShown;

    public MainSyncForm(bool startMinimized, EventWaitHandle showSignal)
    {
        this.startMinimized = startMinimized;
        storage = new SyncStorage();
        config = storage.LoadConfig();
        (appIcon, rawIconHandle) = CreateSatyrIcon();

        Text = "Satyr PMC — Bellum AAR Auto-Uploader";
        Icon = appIcon;
        Size = new Size(560, 520);
        MinimumSize = new Size(540, 490);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = BgDark;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 64,
            BackColor = CardDark,
            Padding = new Padding(16, 10, 16, 10)
        };
        var titleLbl = new Label
        {
            Text = "SATYR PMC · AUTOMATIC AAR UPLOADER",
            ForeColor = SatyrGold,
            Font = new Font("Segoe UI", 11f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(16, 10)
        };
        statusBadgeLabel = new Label
        {
            Text = "Watching Bellum Matches folder in background",
            ForeColor = Color.FromArgb(148, 226, 138),
            Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            AutoSize = true,
            Location = new Point(16, 35)
        };
        statsSummaryLabel = new Label
        {
            Text = "Uploaded: 0",
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            AutoSize = true,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Location = new Point(400, 14)
        };
        headerPanel.Controls.Add(titleLbl);
        headerPanel.Controls.Add(statusBadgeLabel);
        headerPanel.Controls.Add(statsSummaryLabel);

        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 12, 16, 12) };

        var folderLbl = new Label
        {
            Text = "Watched Bellum Folder: %LOCALAPPDATA%\\Project_Bellum\\Saved\\Telemetry\\Matches",
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 8.5f),
            AutoSize = false,
            Location = new Point(16, 8),
            Size = new Size(510, 20),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };

        var tokenHeader = new Label
        {
            Text = "Personal Upload Token (Optional — unlocks Discord match summary DMs & fast batch sync):",
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(16, 34)
        };

        tokenTextBox = new TextBox
        {
            Text = config.Token,
            Location = new Point(16, 57),
            Size = new Size(250, 26),
            BackColor = CardDark,
            ForeColor = SatyrGold,
            BorderStyle = BorderStyle.FixedSingle,
            UseSystemPasswordChar = !string.IsNullOrWhiteSpace(config.Token),
            Anchor = AnchorStyles.Top | AnchorStyles.Left
        };
        tokenTextBox.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await SaveAndVerifyTokenAsync();
        };
        tokenTextBox.Enter += (_, _) => tokenTextBox.UseSystemPasswordChar = false;
        tokenTextBox.Leave += (_, _) => tokenTextBox.UseSystemPasswordChar = !string.IsNullOrWhiteSpace(tokenTextBox.Text);

        var saveTokenBtn = CreateStyledButton("Save & Verify", new Point(274, 55), new Size(132, 28), primary: true);
        saveTokenBtn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        saveTokenBtn.Click += async (_, _) => await SaveAndVerifyTokenAsync();

        tokenStatusLabel = new Label
        {
            Text = string.IsNullOrWhiteSpace(config.Token)
                ? "Mode: Anonymous auto-upload active (get an optional token at satyr.page/auto-upload or /upload-token on Discord)"
                : $"Token configured ({MaskToken(config.Token)})",
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 8.5f),
            AutoSize = false,
            Location = new Point(16, 87),
            Size = new Size(510, 32),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };

        autoStartCheck = new CheckBox
        {
            Text = "Start automatically with Windows (runs quietly in system tray)",
            Checked = SyncStorage.IsAutoStartEnabled(),
            ForeColor = TextPrimary,
            AutoSize = true,
            Location = new Point(16, 123)
        };
        autoStartCheck.CheckedChanged += (_, _) =>
        {
            SyncStorage.SetAutoStart(autoStartCheck.Checked);
            AppendLog(autoStartCheck.Checked ? "Enabled automatic Windows startup." : "Disabled automatic Windows startup.");
        };

        notifyCheck = new CheckBox
        {
            Text = "Show tray notification when a match uploads",
            Checked = config.ShowNotifications,
            ForeColor = TextPrimary,
            AutoSize = true,
            Location = new Point(16, 148)
        };
        notifyCheck.CheckedChanged += (_, _) =>
        {
            config.ShowNotifications = notifyCheck.Checked;
            engine!.UpdateConfig(config);
        };

        watchHtmlCheck = new CheckBox
        {
            Text = "Also watch Astarte Launcher saved .html reports",
            Checked = config.WatchHtmlSaved,
            ForeColor = TextPrimary,
            AutoSize = true,
            Location = new Point(16, 173)
        };
        watchHtmlCheck.CheckedChanged += (_, _) =>
        {
            config.WatchHtmlSaved = watchHtmlCheck.Checked;
            engine!.UpdateConfig(config);
            engine.StartWatchers(ScheduleDebouncedSync);
        };

        syncNowButton = CreateStyledButton("Scan & Upload Matches Now", new Point(16, 204), new Size(215, 32), primary: true);
        syncNowButton.Click += async (_, _) => await TriggerSyncAsync(manual: true);

        var openFolderBtn = CreateStyledButton("Open Matches Folder", new Point(239, 204), new Size(145, 32), primary: false);
        openFolderBtn.Click += (_, _) => OpenMatchesFolder();

        var openSiteBtn = CreateStyledButton("Open satyr.page", new Point(392, 204), new Size(132, 32), primary: false);
        openSiteBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        openSiteBtn.Click += (_, _) => OpenUrl(config.ServerUrl + "/stats");

        var logHeader = new Label
        {
            Text = "Recent Activity:",
            ForeColor = SatyrGold,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(16, 245)
        };

        logListBox = new ListBox
        {
            Location = new Point(16, 266),
            Size = new Size(508, 125),
            BackColor = CardDark,
            ForeColor = TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            HorizontalScrollbar = true,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };

        var footerHint = new Label
        {
            Text = "Closing this window keeps Satyr AAR Sync watching in your system tray. Right-click the gold 'S' tray icon to exit.",
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 8f),
            AutoSize = false,
            Location = new Point(16, 396),
            Size = new Size(508, 22),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };

        body.Controls.AddRange(new Control[]
        {
            folderLbl, tokenHeader, tokenTextBox, saveTokenBtn, tokenStatusLabel,
            autoStartCheck, notifyCheck, watchHtmlCheck,
            syncNowButton, openFolderBtn, openSiteBtn,
            logHeader, logListBox, footerHint
        });

        Controls.Add(body);
        Controls.Add(headerPanel);

        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Open Satyr AAR Sync", null, (_, _) => ShowFromTray());
        trayMenu.Items.Add("Scan & Upload Matches Now", null, async (_, _) => await TriggerSyncAsync(manual: true));
        trayMenu.Items.Add("Open satyr.page Leaderboard", null, (_, _) => OpenUrl(config.ServerUrl + "/stats"));
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Exit Satyr AAR Sync", null, (_, _) => ExitApplication());

        trayIcon = new NotifyIcon
        {
            Icon = appIcon,
            Text = "Satyr PMC — Bellum AAR Auto-Uploader",
            Visible = true,
            ContextMenuStrip = trayMenu
        };
        trayIcon.DoubleClick += (_, _) => ShowFromTray();

        engine = new AarSyncEngine(
            storage,
            config,
            customMatchesDir: null,
            customHtmlDir: null,
            log: AppendLogThreadSafe,
            notifyToast: ShowBalloonThreadSafe);

        UpdateStatsCounter();

        debounceTimer = new System.Windows.Forms.Timer { Interval = 8500 };
        debounceTimer.Tick += async (_, _) =>
        {
            debounceTimer.Stop();
            await TriggerSyncAsync(manual: false);
        };

        // Periodic fallback check recovers missed watcher events, newly created folders, due 24h retries, and transient failures
        // while preserving eco fast-exit when folder stamps and retry queues are unchanged.
        pollTimer = new System.Windows.Forms.Timer { Interval = 60000 };
        pollTimer.Tick += async (_, _) => await TriggerSyncAsync(manual: false, forceScan: false);

        // Start watching on HandleCreated (not Form.Shown) because "--minimized" hides the form in
        // SetVisibleCore(false), meaning Form.Shown never fires until the user opens the tray window.
        HandleCreated += (_, _) => StartBackgroundSyncOnce();
        Shown += (_, _) => StartBackgroundSyncOnce();
        if (IsHandleCreated)
        {
            StartBackgroundSyncOnce();
        }

        // Listen for second instance activation
        Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    if (showSignal.WaitOne(1000))
                    {
                        BeginInvoke(new Action(OnShownBySecondCopy));
                    }
                }
                catch { break; }
            }
        });
    }

    protected override void SetVisibleCore(bool value)
    {
        if (startMinimized && !IsHandleCreated)
        {
            CreateHandle();
            base.SetVisibleCore(false);
            StartBackgroundSyncOnce();
            return;
        }
        base.SetVisibleCore(value);
        if (IsHandleCreated)
        {
            StartBackgroundSyncOnce();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!allowExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!config.MinimizedHintShown)
            {
                config.MinimizedHintShown = true;
                engine.UpdateConfig(config);
                trayIcon.ShowBalloonTip(2500, "Satyr AAR Sync Still Running",
                    "Watching for new Bellum matches in your Windows system tray.", ToolTipIcon.Info);
            }
            return;
        }
        base.OnFormClosing(e);
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    // Another copy was just started, for example from a newly downloaded pre-configured ZIP, and may have saved
    // a new token before handing over to this one: use it now instead of waiting for the old one to be rejected.
    private void OnShownBySecondCopy()
    {
        ShowFromTray();
        if (TryAdoptNewerSavedToken())
        {
            _ = TriggerSyncAsync(manual: false, forceScan: true);
        }
    }

    // The settings file is shared with other copies of this app and with the PowerShell uploader's installer.
    // When it holds a different token than this window, that one was saved later, so switch to it.
    private bool TryAdoptNewerSavedToken()
    {
        string savedToken;
        try { savedToken = (storage.LoadConfig().Token ?? "").Trim(); } catch { return false; }
        if (savedToken.Length == 0 || string.Equals(savedToken, (config.Token ?? "").Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        config.Token = savedToken;
        engine.UpdateConfig(config);
        tokenTextBox.Text = savedToken;
        tokenTextBox.UseSystemPasswordChar = !tokenTextBox.Focused;
        tokenStatusLabel.ForeColor = TextMuted;
        tokenStatusLabel.Text = $"Token configured ({MaskToken(savedToken)})";
        AppendLog("Switched to the newer upload token saved on this PC.");
        return true;
    }

    private void ExitApplication()
    {
        allowExit = true;
        cts.Cancel();
        pollTimer.Stop();
        debounceTimer.Stop();
        trayIcon.Visible = false;
        Close();
    }

    private void StartBackgroundSyncOnce()
    {
        if (backgroundSyncStarted || IsDisposed || !IsHandleCreated) return;
        backgroundSyncStarted = true;
        try
        {
            BeginInvoke(new Action(async () =>
            {
                if (IsDisposed) return;
                engine.StartWatchers(ScheduleDebouncedSync);
                pollTimer.Start();
                AppendLog(Directory.Exists(engine.MatchesDir)
                    ? "Watching Bellum Matches: " + engine.MatchesDir
                    : "Waiting for Bellum Matches folder to be created: " + engine.MatchesDir);
                if (Directory.Exists(engine.ServerAarDir)) AppendLog("Watching Astarte Launcher server AARs: " + engine.ServerAarDir);
                await TriggerSyncAsync(manual: false);
            }));
        }
        catch { }
    }

    private void ScheduleDebouncedSync()
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                debounceTimer.Stop();
                debounceTimer.Start();
            }));
        }
        catch { }
    }

    private async Task SaveAndVerifyTokenAsync()
    {
        var entered = (tokenTextBox.Text ?? "").Trim();
        config.Token = entered;
        engine.UpdateConfig(config);

        if (string.IsNullOrEmpty(entered))
        {
            tokenStatusLabel.ForeColor = TextMuted;
            tokenStatusLabel.Text = "Token cleared. Running in anonymous auto-upload mode.";
            AppendLog("Cleared Personal Upload Token (anonymous mode).");
            return;
        }

        tokenStatusLabel.ForeColor = SatyrGold;
        tokenStatusLabel.Text = "Verifying token with " + config.ServerUrl + " ...";
        try
        {
            var res = await engine.VerifyTokenAsync(config.ServerUrl, entered, cts.Token);
            if (res.Valid)
            {
                var who = !string.IsNullOrWhiteSpace(res.PlayerName) ? res.PlayerName : res.Label ?? res.TokenPrefix;
                tokenStatusLabel.ForeColor = Color.FromArgb(148, 226, 138);
                tokenStatusLabel.Text = $"Verified! Connected as {who} ({res.UploadCount} uploads · Discord DM: {(res.NotifyDiscordDm ? "On" : "Off")})";
                AppendLog($"Token verified for {who}.");
                await TriggerSyncAsync(manual: false);
            }
            else
            {
                tokenStatusLabel.ForeColor = Color.FromArgb(240, 120, 110);
                tokenStatusLabel.Text = res.Error ?? "Invalid or revoked token.";
                AppendLog("Token verification failed: " + tokenStatusLabel.Text);
            }
        }
        catch (Exception ex)
        {
            tokenStatusLabel.ForeColor = Color.FromArgb(240, 120, 110);
            tokenStatusLabel.Text = "Could not reach server: " + ex.Message;
        }
    }

    private async Task TriggerSyncAsync(bool manual, bool forceScan = false)
    {
        try
        {
            if (manual)
            {
                syncNowButton.Enabled = false;
                syncNowButton.Text = "Scanning...";
            }
            var res = await engine.RunSyncPassAsync(cts.Token, skipQuietDelay: manual, forceScan: manual || forceScan);
            if (res.Unauthorized && TryAdoptNewerSavedToken())
            {
                res = await engine.RunSyncPassAsync(cts.Token, skipQuietDelay: manual, forceScan: true);
            }
            if (engine.HasPendingRecentFile)
            {
                ScheduleDebouncedSync();
            }
            UpdateStatsCounter();
            if (res.Unauthorized)
            {
                statusBadgeLabel.ForeColor = Color.FromArgb(240, 120, 110);
                statusBadgeLabel.Text = "Token rejected (401) — update or clear your upload token";
                if (!tokenRejectedNoticeShown)
                {
                    // Uploads stop until the token is fixed, and the window is usually hidden in the tray.
                    tokenRejectedNoticeShown = true;
                    ShowBalloonThreadSafe(
                        "Satyr AAR Sync: matches are not uploading",
                        "satyr.page rejected your upload token. Open Satyr AAR Sync and paste a new one, or clear the box to upload without a token.");
                }
            }
            else
            {
                tokenRejectedNoticeShown = false;
                statusBadgeLabel.ForeColor = Color.FromArgb(148, 226, 138);
                statusBadgeLabel.Text = string.IsNullOrWhiteSpace(res.AuthenticatedAs)
                    ? "Watching Bellum Matches folder in background"
                    : $"Watching Bellum Matches · Connected as {res.AuthenticatedAs}";
            }
            if (manual && res.Uploaded == 0 && res.SkippedExisting == 0 && !res.Unauthorized)
            {
                AppendLog("Scan complete — all local Bellum matches are already uploaded.");
            }
        }
        catch (Exception ex)
        {
            AppendLog("Sync error: " + ex.Message);
        }
        finally
        {
            if (manual)
            {
                syncNowButton.Enabled = true;
                syncNowButton.Text = "Scan & Upload Matches Now";
            }
        }
    }

    private void UpdateStatsCounter()
    {
        statsSummaryLabel.Text = $"Total Uploaded: {engine.CareerUploaded}";
        statsSummaryLabel.Left = ClientSize.Width - statsSummaryLabel.Width - 18;
    }

    private void AppendLogThreadSafe(string text)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => AppendLog(text))); } catch { }
            return;
        }
        AppendLog(text);
    }

    private void AppendLog(string text)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {text}";
        logListBox.Items.Insert(0, line);
        while (logListBox.Items.Count > 150)
        {
            logListBox.Items.RemoveAt(logListBox.Items.Count - 1);
        }
        UpdateStatsCounter();
    }

    private void ShowBalloonThreadSafe(string title, string body)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => trayIcon.ShowBalloonTip(3000, title, body, ToolTipIcon.Info))); } catch { }
            return;
        }
        trayIcon.ShowBalloonTip(3000, title, body, ToolTipIcon.Info);
    }

    private void OpenMatchesFolder()
    {
        var dir = Directory.Exists(engine.MatchesDir)
            ? engine.MatchesDir
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); } catch { }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri is null ||
                (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }

    private static string MaskToken(string token) =>
        token.Length <= 14 ? token : token.Substring(0, 14) + "...";

    private static Button CreateStyledButton(string text, Point location, Size size, bool primary)
    {
        var btn = new Button
        {
            Text = text,
            Location = location,
            Size = size,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Color.FromArgb(62, 50, 26) : CardDark,
            ForeColor = primary ? SatyrGold : TextPrimary,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderColor = BorderGold;
        btn.FlatAppearance.BorderSize = 1;
        return btn;
    }

    private static (Icon ManagedIcon, IntPtr RawHandle) CreateSatyrIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bgBrush = new SolidBrush(Color.FromArgb(24, 22, 19));
            using var goldPen = new Pen(SatyrGold, 2.2f);
            using var goldBrush = new SolidBrush(SatyrGold);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
            g.DrawEllipse(goldPen, 2, 2, 28, 28);
            using var font = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("S", font, goldBrush, new RectangleF(0, 1, 32, 32), sf);
        }
        var hIcon = bmp.GetHicon();
        var cloned = (Icon)Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        return (cloned, IntPtr.Zero);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            cts.Cancel();
            pollTimer.Dispose();
            debounceTimer.Dispose();
            trayIcon.Dispose();
            engine.Dispose();
            appIcon.Dispose();
            cts.Dispose();
        }
        if (rawIconHandle != IntPtr.Zero) DestroyIcon(rawIconHandle);
        base.Dispose(disposing);
    }
}
