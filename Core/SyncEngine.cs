using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeSync;

public enum Resolution { Auto, KeepLocal, TakeCloud }

public sealed record BackupItem(string SessionId, string Source, string Reference, DateTimeOffset Created, string Label, bool Current);

/// <summary>
/// Keeps each subscribed conversation equal to the cloud head.
///
/// A conversation is found by its Claude Desktop id (local_…), which never changes; its transcript does —
/// rewinding starts a new one and lists the old ones in priorCliSessionIds. All transcripts travel together.
///
/// Decisions compare the set of entry ids (uuid) across those transcripts, not raw bytes: Claude appends
/// bookkeeping lines whenever a conversation is merely opened, and a rewind removes the abandoned branch.
///   cloud unchanged since the last agreement → this computer's state is uploaded as it is,
///   this computer unchanged since then       → the cloud version is applied,
///   both changed → local ⊆ cloud: download, cloud ⊆ local: upload, otherwise a real conflict.
/// </summary>
public sealed class SyncEngine(AppConfig config, ICloudApi cloud, LocalClaude claude, string home, Func<ClaudeSnapshot>? processes = null)
{
    public const long MaxPackageBytes = 100L * 1024 * 1024;
    /// <summary>Largest package one upload may carry (the Worker's request limit). Bigger conversations move
    /// their images out into blobs (package version 2).</summary>
    public long PackageLimit { get; init; } = MaxPackageBytes;
    /// <summary>A conversation that is open in Claude is uploaded only after it has been quiet this long.</summary>
    public TimeSpan IdleTime { get; init; } = TimeSpan.FromSeconds(30);
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    private string StatePath => Path.Combine(home, "state.json");
    private string Folder(string name) => Path.Combine(home, name);
    private static string P(JsonNode? node, string key) => node?[key]?.ToString() ?? "";
    private static SessionReport Of(SyncStatus status, string message = "") => SessionReport.Of(status, message);

    public SyncState LoadState() => Store.Load<SyncState>(StatePath);
    public ClaudeSnapshot Processes() => (processes ?? ClaudeProcesses.Snapshot)();

    /// <param name="Others">Records kept by the other Claude accounts signed in on this computer.</param>
    private sealed record Context(Dictionary<string, JsonNode> Cloud, SyncState State, ClaudeSnapshot Processes,
        IReadOnlyList<LocalSession> Local, IReadOnlyList<LocalSession> Others);

    // Sync runs every minute and conversations can be hundreds of MB (screenshots). Decisions need only the
    // entry ids, so those are cached per file and per cloud version; contents are read only to upload or write.

    /// <summary>A conversation on this computer. Its transcripts are read only when needed (upload, conflict copy).</summary>
    private sealed class LocalCopy(LocalSession session, HashSet<string> ids, DateTime transcriptWrite, DateTime lastWrite)
    {
        public LocalSession Session { get; } = session;
        public HashSet<string> Ids { get; } = ids;
        public string Sig { get; } = Transcript.Signature(ids);
        public DateTime TranscriptWrite { get; } = transcriptWrite;
        public DateTime LastWrite { get; } = lastWrite;
        private Transcript? current;
        private Dictionary<string, byte[]>? prior;
        public Transcript Current => current ??= Transcript.Parse(Store.ReadShared(Session.TranscriptPath!), trimPartialTail: true);
        public IReadOnlyDictionary<string, byte[]> Prior => prior ??= Session.PriorTranscripts.ToDictionary(
            x => x.Key, x => Transcript.Parse(Store.ReadShared(x.Value), trimPartialTail: true).Bytes, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>What sync decisions need from a cloud version, kept per cached package (a version never changes).</summary>
    private sealed record RemoteSummary(string SessionId, string CliSessionId, HashSet<string> TranscriptIds, HashSet<string> Ids,
        string Sig, string Hash, JsonNode Meta);

    /// <summary>A cloud version. The package itself is unpacked only to write it into Claude's files.</summary>
    private sealed class Remote(string head, string cachePath, RemoteSummary summary, Func<Task<Package>> load)
    {
        public string Head { get; } = head;
        public HashSet<string> Ids => summary.Ids;
        public string Sig => summary.Sig;
        /// <summary>Server-compatible transcript hash of this version.</summary>
        public string Hash => summary.Hash;
        public JsonNode Meta => summary.Meta;
        public string CliSessionId => summary.CliSessionId;
        /// <summary>Current and earlier transcript ids of this version.</summary>
        public HashSet<string> TranscriptIds => summary.TranscriptIds;
        public byte[] Blob => File.ReadAllBytes(cachePath);
        private Package? package;
        public async Task<Package> Package() => package ??= await load();
    }

    private static readonly ConcurrentDictionary<string, (long Length, DateTime Write, HashSet<string> Ids)> ScannedIds = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, RemoteSummary> Summaries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Entry ids of a transcript file, scanned again only when its size or write time changes.</summary>
    private static HashSet<string> IdsOf(string path)
    {
        var file = new FileInfo(path);
        var (length, write) = (file.Length, file.LastWriteTimeUtc);
        if (ScannedIds.TryGetValue(path, out var known) && known.Length == length && known.Write == write) return known.Ids;
        var ids = Transcript.ScanIds(path);
        ScannedIds[path] = (length, write, ids);
        return ids;
    }

    private async Task<Context> Load()
    {
        var library = await cloud.Library();
        var sessions = new Dictionary<string, JsonNode>();
        foreach (var node in library["sessions"]?.AsArray() ?? []) if (node is not null) sessions[P(node, "id")] = node;
        var (mine, others) = claude.AllSessions();
        return new(sessions, LoadState(), Processes(), mine, others);
    }

    /// <summary>The Desktop conversation behind a subscription: by Desktop id first, then by any of its transcript ids.</summary>
    private static LocalSession? FindLocal(Subscription sub, JsonNode? cloudSession, IReadOnlyList<LocalSession> local)
    {
        var desktopId = P(cloudSession, "desktop_session_id");
        return local.FirstOrDefault(x => desktopId.Length > 0 && x.DesktopId == desktopId)
            ?? local.FirstOrDefault(x => x.Owns(sub.CliSessionId));
    }

    /// <summary>
    /// The fullest copy of the conversation on this computer. Usually the signed-in account's record, but if
    /// the conversation was continued under another Claude account (e.g. after hitting a usage limit) that
    /// account's record points at the newer transcripts and the signed-in one only at the older ones.
    /// Another account's copy is taken only if it holds everything the signed-in one does and more: activity
    /// times cannot decide this, Claude Desktop bumps them when a stale record is merely opened.
    /// </summary>
    private static LocalCopy? FullestCopy(Subscription sub, JsonNode? cloudSession, LocalSession? session, IReadOnlyList<LocalSession> others)
    {
        var desktopId = P(cloudSession, "desktop_session_id");
        var copy = session?.TranscriptPath is null ? null : ReadLocal(session);
        foreach (var other in others.Where(x => x.TranscriptPath is not null && ((desktopId.Length > 0 && x.DesktopId == desktopId) || x.Owns(sub.CliSessionId))))
        {
            if (copy is not null && TranscriptIds(copy.Session).SetEquals(TranscriptIds(other))) continue; // same files, same entries
            var candidate = ReadLocal(other);
            if (copy is null || (candidate.Ids.Count > copy.Ids.Count && copy.Ids.IsSubsetOf(candidate.Ids))) copy = candidate;
        }
        return copy;
    }

    /// <summary>The transcripts on disk that a record covers.</summary>
    private static HashSet<string> TranscriptIds(LocalSession session)
        => new(session.PriorTranscripts.Keys.Append(session.CliId), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// This copy lacks entries the cloud version has and adds nothing: no entry and no transcript the cloud
    /// version does not already have. That is an older view of the conversation (typically another Claude
    /// account's record that missed the newer messages), not a change made here. A rewind is a change: it
    /// starts a new transcript.
    /// </summary>
    private static bool OlderView(LocalCopy local, Remote remote)
        => local.Ids.IsProperSubsetOf(remote.Ids)
            && TranscriptIds(local.Session).IsSubsetOf(remote.TranscriptIds);

    public async Task<IReadOnlyList<SessionReport>> SyncAll(CancellationToken cancel = default)
    {
        var subscriptions = config.Subscriptions.ToList();
        if (subscriptions.Count == 0) return [];
        var context = await Load();
        var reports = new List<SessionReport>();
        foreach (var sub in subscriptions)
        {
            cancel.ThrowIfCancellationRequested();
            reports.Add(await Run(sub, context, Resolution.Auto));
        }
        return reports;
    }

    public async Task<SessionReport> SyncOne(string sessionId, Resolution resolution = Resolution.Auto)
    {
        var sub = config.Subscriptions.FirstOrDefault(x => x.SessionId == sessionId)
            ?? throw new InvalidOperationException(L.NotSyncedHere);
        return await Run(sub, await Load(), resolution);
    }

    private async Task<SessionReport> Run(Subscription sub, Context context, Resolution resolution)
    {
        SessionReport report;
        try { report = await Sync(sub, context, resolution); }
        catch (CloudException ex) when (ex.IsVersionConflict)
        { report = Of(SyncStatus.Retry, L.RetryConcurrent); }
        catch (Exception ex)
        {
            Store.Log($"Sync {sub.SessionId}: {ex}");
            report = Of(SyncStatus.Error, ex.Message);
        }
        report.SessionId = sub.SessionId;
        report.At = DateTimeOffset.Now;
        context.State.Reports[sub.SessionId] = report;
        Store.Save(StatePath, context.State);
        return report;
    }

    private async Task<SessionReport> Sync(Subscription sub, Context context, Resolution resolution)
    {
        var map = config.Projects.FirstOrDefault(x => x.Id == sub.ProjectId);
        if (map is null) return Of(SyncStatus.NeedsFolder, L.NoFolderSelected);
        if (!Directory.Exists(map.Path)) return Of(SyncStatus.NeedsFolder, L.FolderMissing(map.Path));
        if (!context.Cloud.TryGetValue(sub.SessionId, out var cloudSession))
            return Of(SyncStatus.MissingCloud, L.RemovedFromCloud);

        var head = P(cloudSession, "head_version_id");
        var baseline = context.State.Base.GetValueOrDefault(sub.SessionId) ?? new SyncBase();
        // session: the signed-in account's record, where downloads are written.
        // local: the fullest copy on this computer, which may be another account's record (see FullestCopy).
        var session = FindLocal(sub, cloudSession, context.Local);
        var local = FullestCopy(sub, cloudSession, session, context.Others);

        if (head.Length == 0)
            return local is null
                ? Of(SyncStatus.MissingLocal, L.NeverUploaded)
                : await Upload(sub, map, local, "", baseline, context, userInitiated: resolution != Resolution.Auto);

        Remote? remote = null;
        if (resolution == Resolution.Auto && local is not null && head == baseline.Head)
        {
            if (baseline.Sig is null && local.Session.PriorTranscripts.Count == 0 && baseline.Hash == Transcript.LegacyHash(local.Current.Bytes, local.Session.Cwd))
            {
                baseline.Sig = local.Sig; // state written by version 1
                context.State.Base[sub.SessionId] = baseline;
            }
            if (baseline.Sig == local.Sig)
            {
                // Opening a conversation does not count. But each Claude account keeps its own record of the
                // conversation (title, activity time…): after switching accounts it can lag behind the cloud
                // even though the shared transcript is identical.
                if (!RecordBehind(session, CachedMeta(sub.SessionId, head))) return Of(SyncStatus.UpToDate);
            }
            else if (baseline.Sig is not null)
            {
                // Nobody else published since we last agreed, so whatever changed here — new messages or a
                // rewind that dropped some — is the conversation's current state. Except an older view of the
                // conversation: uploading it would drop the newer messages. Compare entries below instead.
                remote = await FetchOrNull(sub, cloudSession, head);
                if (remote is null || !OlderView(local, remote))
                    return await Upload(sub, map, local, head, baseline, context, userInitiated: false);
            }
        }

        if (remote is null)
        {
            remote = await FetchOrNull(sub, cloudSession, head);
            if (remote is null)
            {
                if (local is null) throw new CloudException(L.VersionNotFound, HttpStatusCode.NotFound);
                return await Upload(sub, map, local, head, baseline, context, userInitiated: resolution != Resolution.Auto);
            }
        }
        if (local is null) return await Install(sub, map, session, remote, context, remote.Ids.Count);

        var localOnly = local.Ids.Count(id => !remote.Ids.Contains(id));
        var remoteOnly = remote.Ids.Count(id => !local.Ids.Contains(id));
        if (localOnly == 0 && remoteOnly == 0)
        {
            if (resolution != Resolution.KeepLocal && RecordBehind(session, remote.Meta))
                return await RefreshRecord(sub, map, session, remote, context);
            context.State.Base[sub.SessionId] = new SyncBase { Head = head, Hash = remote.Hash, Sig = remote.Sig, SyncedAt = DateTimeOffset.Now };
            return Of(SyncStatus.UpToDate);
        }
        if (resolution == Resolution.KeepLocal || (resolution == Resolution.Auto && remoteOnly == 0))
            return await Upload(sub, map, local, head, baseline, context, userInitiated: resolution != Resolution.Auto,
                replaces: resolution == Resolution.KeepLocal ? head : null);
        // Nothing changed here since we last agreed: the cloud version is simply newer (it may also have
        // dropped entries, e.g. the other computer rewound or resolved a conflict the other way).
        var unchangedHere = baseline.Sig is not null && local.Sig == baseline.Sig;
        if (resolution == Resolution.TakeCloud || localOnly == 0 || unchangedHere)
            return await Install(sub, map, session, remote, context, remoteOnly);

        SaveConflict(sub, map, local, remote, baseline);
        return new SessionReport
        {
            Status = SyncStatus.Conflict, LocalOnly = localOnly, RemoteOnly = remoteOnly, RemoteHead = head,
            Message = L.ConflictMessage
        };
    }

    private static LocalCopy ReadLocal(LocalSession session)
    {
        var transcriptWrite = File.GetLastWriteTimeUtc(session.TranscriptPath!);
        var lastWrite = new[] { transcriptWrite, File.Exists(session.MetaPath) ? File.GetLastWriteTimeUtc(session.MetaPath) : DateTime.MinValue }
            .Concat(session.PriorTranscripts.Values.Select(File.GetLastWriteTimeUtc)).Max();
        var ids = new HashSet<string>(IdsOf(session.TranscriptPath!), StringComparer.Ordinal);
        foreach (var path in session.PriorTranscripts.Values) ids.UnionWith(IdsOf(path));
        return new(session, ids, transcriptWrite, lastWrite);
    }

    /// <summary>Why a cloud version cannot be written into Claude's files right now, or null if it can.</summary>
    public string? InstallBlocker(Subscription sub, LocalSession? session, ClaudeSnapshot snapshot)
    {
        if (snapshot.DesktopRunning) return L.BlockedDesktop;
        if (snapshot.IsOpen(sub.CliSessionId) || (session is not null && snapshot.IsOpen(session.CliId)))
            return L.BlockedTerminal;
        if (snapshot.AnonymousCli && session?.TranscriptPath is { } path && File.Exists(path)
            && UtcNow() - File.GetLastWriteTimeUtc(path) < TimeSpan.FromMinutes(10))
            return L.BlockedMaybeTerminal;
        return null;
    }

    private async Task<SessionReport> Install(Subscription sub, ProjectMap map, LocalSession? session, Remote remote, Context context, int remoteOnly)
    {
        if (InstallBlocker(sub, session, context.Processes) is { } reason)
            return new SessionReport { Status = SyncStatus.PendingDownload, Message = reason, RemoteOnly = remoteOnly, RemoteHead = remote.Head };
        WriteToClaude(sub, map, session, await remote.Package());
        context.State.Base[sub.SessionId] = new SyncBase { Head = remote.Head, Hash = remote.Hash, Sig = remote.Sig, SyncedAt = DateTimeOffset.Now };
        return new SessionReport { Status = SyncStatus.Downloaded, RemoteOnly = remoteOnly };
    }

    private static readonly TimeSpan RecordSlack = TimeSpan.FromMinutes(1);

    /// <summary>The cloud has newer activity than this record of the conversation.</summary>
    private static bool RecordOutdated(LocalSession session, JsonNode? cloudMeta)
        => long.TryParse(P(cloudMeta, "lastActivityAt"), out var cloud)
            && cloud - session.LastActivity.ToUnixTimeMilliseconds() > RecordSlack.TotalMilliseconds;

    /// <summary>The signed-in account has no record of the conversation, or an outdated one: older activity, or
    /// pointing at an earlier transcript than the cloud version (its activity time alone is not reliable).</summary>
    private static bool RecordBehind(LocalSession? session, JsonNode? cloudMeta)
        => session?.TranscriptPath is null
            || (P(cloudMeta, "cliSessionId") is { Length: > 0 } cli && !cli.Equals(session.CliId, StringComparison.OrdinalIgnoreCase))
            || RecordOutdated(session, cloudMeta);

    /// <summary>session.json of the cached package for the cloud head, read without unpacking the transcript.</summary>
    private JsonNode? CachedMeta(string sessionId, string head)
    {
        var path = CachePath(sessionId, head);
        if (!File.Exists(path)) return null;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (zip.GetEntry("session.json") is not { } entry) return null;
            using var stream = entry.Open();
            return JsonNode.Parse(stream);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { return null; }
    }

    /// <summary>Transcripts already agree; only this account's record of the conversation is behind.</summary>
    private async Task<SessionReport> RefreshRecord(Subscription sub, ProjectMap map, LocalSession? session, Remote remote, Context context)
    {
        if (InstallBlocker(sub, session, context.Processes) is { } reason)
            return new SessionReport { Status = SyncStatus.PendingDownload, Message = L.RecordOutdated + reason, RemoteHead = remote.Head };
        // If the cloud version moved to a new transcript (rewind, or continued under another account), the
        // record must point at it: do the full write.
        var sameTranscript = session?.TranscriptPath is not null
            && remote.CliSessionId.Equals(session.CliId, StringComparison.OrdinalIgnoreCase);
        WriteToClaude(sub, map, session, await remote.Package(), recordOnly: sameTranscript);
        context.State.Base[sub.SessionId] = new SyncBase { Head = remote.Head, Hash = remote.Hash, Sig = remote.Sig, SyncedAt = DateTimeOffset.Now };
        return Of(SyncStatus.Downloaded);
    }

    /// <param name="blobs">If given, images are moved out of the transcripts into it (see <see cref="Package"/>).</param>
    private byte[] PackLocal(LocalCopy local, ProjectMap map, string parentHash, string? replaces = null, Dictionary<string, byte[]>? blobs = null)
    {
        var session = local.Session;
        var cwd = session.Cwd.Length > 0 ? session.Cwd : map.Path;
        return Package.Pack(Store.ReadShared(session.MetaPath), local.Current.Bytes, cwd,
            Path.GetFileName(Path.GetDirectoryName(session.TranscriptPath)) ?? "", parentHash, replaces, local.Prior, blobs);
    }

    private async Task<SessionReport> Upload(Subscription sub, ProjectMap map, LocalCopy local, string expectedHead, SyncBase baseline, Context context,
        bool userInitiated, string? replaces = null)
    {
        var quiet = UtcNow() - local.LastWrite;
        var open = context.Processes.IsOpen(local.Session.CliId) || context.Processes.IsOpen(sub.CliSessionId);
        if ((open && quiet < IdleTime) || (!userInitiated && quiet < TimeSpan.FromSeconds(3)))
            return Of(SyncStatus.WaitingIdle, L.Typing);

        // Only conversations too big for one upload use the blob format, so smaller ones keep working with
        // older ClaudeSync versions and servers.
        var raw = local.Current.Bytes.LongLength + local.Prior.Values.Sum(x => (long)x.Length);
        var blobs = raw > PackageLimit ? new Dictionary<string, byte[]>(StringComparer.Ordinal) : null;
        var package = PackLocal(local, map, baseline.Hash ?? "", replaces, blobs);
        if (package.Length > PackageLimit) return Of(SyncStatus.Error, L.PackageTooBig(package.Length / 1024 / 1024));
        if (File.GetLastWriteTimeUtc(local.Session.TranscriptPath!) != local.TranscriptWrite)
            return Of(SyncStatus.WaitingIdle, L.Typing);
        if (blobs is { Count: > 0 }) await PushBlobs(sub.SessionId, blobs);

        var cwd = local.Session.Cwd.Length > 0 ? local.Session.Cwd : map.Path;
        var hash = Transcript.LegacyHash(local.Current.Bytes, cwd);
        var id = await cloud.Upload(sub.SessionId, package, config.DeviceId, expectedHead, hash);
        Cache(sub.SessionId, id, package);
        context.State.Base[sub.SessionId] = new SyncBase { Head = id, Hash = hash, Sig = local.Sig, SyncedAt = DateTimeOffset.Now };
        return Of(SyncStatus.Uploaded);
    }

    // ---- cloud packages -----------------------------------------------------------------------------

    private string CachePath(string sessionId, string head) => Path.Combine(Folder("cache"), $"{sessionId}-{head}.zip");

    private void Cache(string sessionId, string head, byte[] package)
    {
        try
        {
            var folder = Folder("cache");
            if (Directory.Exists(folder))
                foreach (var old in Directory.GetFiles(folder, sessionId + "-*.zip")) File.Delete(old);
            foreach (var key in Summaries.Keys.Where(x => Path.GetFileName(x).StartsWith(sessionId + "-", StringComparison.OrdinalIgnoreCase)))
                Summaries.TryRemove(key, out _);
            Store.Atomic(CachePath(sessionId, head), package);
            CollectBlobs();
        }
        catch (IOException ex) { Store.Log("Cache write failed: " + ex.Message); }
    }

    // ---- blobs: images of conversations too big for one upload -----------------------------------------

    private string BlobPath(string id) => Path.Combine(Folder("blobs"), id);

    private void KeepBlob(string id, byte[] content)
    {
        if (!File.Exists(BlobPath(id))) Store.Atomic(BlobPath(id), content);
    }

    /// <summary>Uploads the blobs the cloud does not have yet (each image once, ever) and keeps them locally
    /// so this computer's own cached package can be opened.</summary>
    private async Task PushBlobs(string sessionId, Dictionary<string, byte[]> blobs)
    {
        foreach (var id in await cloud.MissingBlobs(sessionId, blobs.Keys.ToArray()))
            if (blobs.TryGetValue(id, out var content)) await cloud.UploadBlob(sessionId, id, content);
        foreach (var (id, content) in blobs) KeepBlob(id, content);
    }

    /// <summary>Unpacks a cloud package, downloading the blobs it needs that are not on this computer yet.</summary>
    private async Task<Package> Open(string sessionId, byte[] blob)
    {
        foreach (var id in Package.BlobsOf(blob))
        {
            if (File.Exists(BlobPath(id))) continue;
            var content = await cloud.DownloadBlob(sessionId, id);
            if (Transcript.Hash(content) != id) throw new InvalidDataException(L.DownloadNotVerified);
            KeepBlob(id, content);
        }
        return Package.Unpack(blob, id => File.ReadAllBytes(BlobPath(id)));
    }

    /// <summary>Deletes local blobs that no cached or saved-conflict package refers to any more.</summary>
    private void CollectBlobs()
    {
        var folder = Folder("blobs");
        if (!Directory.Exists(folder)) return;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var zip in new[] { Folder("cache"), Folder("conflicts") }.Where(Directory.Exists).SelectMany(x => Directory.GetFiles(x, "*.zip")))
        {
            try { used.UnionWith(Package.BlobsOf(File.ReadAllBytes(zip))); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { return; } // unsure: keep everything
        }
        foreach (var file in Directory.GetFiles(folder))
            if (!used.Contains(Path.GetFileName(file)))
                try { File.Delete(file); } catch (IOException) { }
    }

    private static bool BelongsTo(Package package, Subscription sub, JsonNode? cloudSession)
        => BelongsTo(package.SessionId, package.Prior.Keys.Append(package.CliSessionId), sub, cloudSession);

    private static bool BelongsTo(string desktopSessionId, IEnumerable<string> transcriptIds, Subscription sub, JsonNode? cloudSession)
    {
        var desktopId = P(cloudSession, "desktop_session_id");
        return (desktopId.Length > 0 && desktopSessionId == desktopId)
            || transcriptIds.Contains(sub.CliSessionId, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The cloud head, or null if its package is gone from storage.</summary>
    private async Task<Remote?> FetchOrNull(Subscription sub, JsonNode? cloudSession, string head)
    {
        try { return await Fetch(sub, cloudSession, head); }
        catch (CloudException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            // Nothing can ever be downloaded from this version. The caller publishes this computer's copy
            // on top; earlier versions stay in Backups.
            Store.Log($"Sync {sub.SessionId}: head {head} has no package");
            return null;
        }
    }

    private async Task<Remote> Fetch(Subscription sub, JsonNode? cloudSession, string head)
    {
        var cached = CachePath(sub.SessionId, head);
        if (!File.Exists(cached))
        {
            var versions = await cloud.Versions(sub.SessionId);
            var version = versions.FirstOrDefault(x => P(x, "id") == head) ?? throw new InvalidDataException(L.VersionNotFound);
            var blob = await cloud.Download(head);
            if (P(version, "package_hash") is { Length: > 0 } expected && Transcript.Hash(blob) != expected)
                throw new InvalidDataException(L.DownloadNotVerified);
            Cache(sub.SessionId, head, blob);
            if (!File.Exists(cached)) throw new IOException(L.VersionNotFound); // cache write failed (logged)
        }
        if (!Summaries.TryGetValue(cached, out var summary))
        {
            var package = await Open(sub.SessionId, File.ReadAllBytes(cached));
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var transcript in package.Transcripts) ids.UnionWith(Transcript.Parse(transcript).Ids);
            summary = new RemoteSummary(package.SessionId, package.CliSessionId,
                package.Prior.Keys.Append(package.CliSessionId).ToHashSet(StringComparer.OrdinalIgnoreCase), ids,
                Transcript.Signature(ids), Transcript.LegacyHash(package.TranscriptBytes, package.SourceCwd), package.Meta);
            Summaries[cached] = summary;
        }
        if (!BelongsTo(summary.SessionId, summary.TranscriptIds, sub, cloudSession)) throw new InvalidDataException(L.PackageOtherConversation);
        return new Remote(head, cached, summary, () => Open(sub.SessionId, File.ReadAllBytes(cached)));
    }

    private void SaveConflict(Subscription sub, ProjectMap map, LocalCopy local, Remote remote, SyncBase baseline)
    {
        var folder = Folder("conflicts");
        var cloudCopy = Path.Combine(folder, $"{sub.SessionId}-{remote.Head}-cloud.zip");
        if (!File.Exists(cloudCopy)) Store.Atomic(cloudCopy, remote.Blob);
        Store.Atomic(Path.Combine(folder, $"{sub.SessionId}-{remote.Head}-local.zip"), PackLocal(local, map, baseline.Hash ?? ""));
    }

    // ---- writing into Claude's files ------------------------------------------------------------------

    // Fields tied to this computer's Claude Desktop (Remote Control bridge); never copied from another device.
    private static readonly string[] DeviceKeys = ["bridgeSessionIds", "remoteControlUserEnabled", "remoteControlAutoEligible", "steeredByRemoteClient"];

    /// <param name="recordOnly">Update Claude Desktop's record of the conversation and leave the transcripts alone.</param>
    private void WriteToClaude(Subscription sub, ProjectMap map, LocalSession? session, Package package, bool recordOnly = false)
    {
        var metaPath = session?.MetaPath ?? Path.Combine(claude.Group(), package.SessionId + ".json");
        JsonObject? existingMeta = null;
        if (File.Exists(metaPath))
        {
            existingMeta = JsonNode.Parse(Store.ReadShared(metaPath)) as JsonObject;
            if (P(existingMeta, "sessionId") != package.SessionId)
                throw new InvalidOperationException(L.OtherConversationHere);
        }
        // Claude Code looks transcripts up in the folder named after the conversation's cwd.
        var folder = session?.TranscriptPath is { } currentPath && session.Cwd.Equals(map.Path, StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(currentPath)!
            : Path.Combine(claude.ProjectsRoot, LocalClaude.Slug(map.Path));
        var targets = package.Prior.ToDictionary(x => Path.Combine(folder, x.Key + ".jsonl"), x => x.Value, StringComparer.OrdinalIgnoreCase);
        targets[Path.Combine(folder, package.CliSessionId + ".jsonl")] = package.TranscriptBytes;
        var existing = session is null ? [] : session.PriorTranscripts.Values.Prepend(session.TranscriptPath).OfType<string>().ToArray();
        var stale = existing.Where(x => !targets.ContainsKey(x)).ToArray();
        if (recordOnly) { targets.Clear(); stale = []; }

        Backup(sub.CliSessionId, targets.Keys.Concat(stale).Prepend(metaPath).Where(File.Exists));

        var source = package.SourceCwd;
        var meta = (JsonObject)Relocate(package.Meta.DeepClone(), source, map.Path)!;
        meta["cwd"] = map.Path;
        // New messages surface an archived conversation; a plain record refresh keeps what the user chose here.
        meta["isArchived"] = recordOnly && existingMeta?["isArchived"] is { } archived ? archived.DeepClone() : false;
        meta.Remove("transcriptUnavailable");
        foreach (var key in DeviceKeys)
        {
            meta.Remove(key);
            if (existingMeta?[key] is { } mine) meta[key] = mine.DeepClone();
        }

        foreach (var (path, bytes) in targets) Store.Atomic(path, Transcript.Relocate(bytes, source, map.Path));
        Store.Atomic(metaPath, Encoding.UTF8.GetBytes(meta.ToJsonString(Store.Json)));
        foreach (var path in stale) File.Delete(path);
    }

    /// <summary>Rewrites every string in the metadata that is the source folder or inside it
    /// (cwd, originCwd, rewindEdges[].cwd, "folder\0branch" entries, …).</summary>
    private static JsonNode? Relocate(JsonNode? node, string source, string target)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(x => x.Key).ToArray())
                    if (Relocate(obj[key], source, target) is var child && !ReferenceEquals(child, obj[key])) obj[key] = child;
                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    if (Relocate(array[i], source, target) is var item && !ReferenceEquals(item, array[i])) array[i] = item;
                return array;
            case JsonValue value when value.TryGetValue<string>(out var text):
                var cut = text.IndexOf('\0') is var c && c >= 0 ? c : text.Length;
                var moved = Transcript.RelocatePath(text[..cut], source, target) + text[cut..];
                return moved == text ? value : JsonValue.Create(moved);
            default:
                return node;
        }
    }

    private void Backup(string cliId, IEnumerable<string> files)
    {
        var existing = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (existing.Length == 0) return;
        var root = Folder("backups");
        var target = Path.Combine(root, cliId + "-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ"));
        Directory.CreateDirectory(target);
        foreach (var path in existing) Store.Atomic(Path.Combine(target, Path.GetFileName(path)), Store.ReadShared(path));
        // Automatic backups of one conversation: keep the newest ten.
        foreach (var old in Directory.GetDirectories(root, cliId + "-*").OrderDescending(StringComparer.Ordinal).Skip(10))
        {
            try { Directory.Delete(old, true); } catch (IOException) { }
        }
    }

    // ---- backups & restore ----------------------------------------------------------------------------

    public async Task<IReadOnlyList<BackupItem>> Backups(string sessionId, string cliId)
    {
        var result = new List<BackupItem>();
        var library = await cloud.Library();
        var session = library["sessions"]?.AsArray().FirstOrDefault(x => P(x, "id") == sessionId);
        var head = P(session, "head_version_id");
        var devices = (library["devices"]?.AsArray() ?? []).Where(x => x is not null).ToDictionary(x => P(x, "id"), x => P(x, "name"));
        foreach (var version in await cloud.Versions(sessionId))
        {
            var stamp = DateTimeOffset.TryParse(P(version, "created_at"), out var date) ? date : DateTimeOffset.MinValue;
            var device = devices.GetValueOrDefault(P(version, "author_device_id"));
            result.Add(new(sessionId, "cloud", P(version, "id"), stamp, device is { Length: > 0 } ? L.CloudVersion + " · " + device : L.CloudVersion, P(version, "id") == head));
        }
        var conflicts = Folder("conflicts");
        if (Directory.Exists(conflicts))
            foreach (var file in Directory.GetFiles(conflicts, sessionId + "-*.zip"))
                result.Add(new(sessionId, "zip", file, File.GetLastWriteTime(file),
                    file.EndsWith("-local.zip", StringComparison.Ordinal) ? L.ConflictLocalCopy : L.ConflictCloudCopy, false));
        var backups = Folder("backups");
        if (Directory.Exists(backups))
            foreach (var folder in Directory.GetDirectories(backups, cliId + "-*"))
                result.Add(new(sessionId, "folder", folder, Directory.GetCreationTime(folder), L.AutoBackup, false));
        return result.OrderByDescending(x => x.Created).ToArray();
    }

    /// <summary>Writes a backup into Claude's files and publishes it as the newest cloud version.</summary>
    public async Task<SessionReport> Restore(BackupItem item)
    {
        var sub = config.Subscriptions.FirstOrDefault(x => x.SessionId == item.SessionId)
            ?? throw new InvalidOperationException(L.RestoreNeedsSync);
        var map = config.Projects.FirstOrDefault(x => x.Id == sub.ProjectId)
            ?? throw new InvalidOperationException(L.NoFolderSelected);
        var context = await Load();
        var cloudSession = context.Cloud.GetValueOrDefault(sub.SessionId);
        var session = FindLocal(sub, cloudSession, context.Local);
        if (InstallBlocker(sub, session, context.Processes) is { } reason)
            throw new InvalidOperationException(L.RestoreNeedsClosed + reason);

        byte[] blob = item.Source switch
        {
            "cloud" => await cloud.Download(item.Reference),
            "zip" => File.ReadAllBytes(item.Reference),
            "folder" => PackFolder(item.Reference),
            _ => throw new InvalidOperationException(L.UnknownBackup)
        };
        var package = await Open(sub.SessionId, blob);
        if (!BelongsTo(package, sub, cloudSession)) throw new InvalidDataException(L.BackupOtherConversation);
        WriteToClaude(sub, map, session, package);
        return await SyncOne(sub.SessionId, Resolution.KeepLocal);
    }

    private static byte[] PackFolder(string folder)
    {
        var metaBytes = File.ReadAllBytes(Directory.GetFiles(folder, "local_*.json").Single());
        var meta = JsonNode.Parse(metaBytes);
        var transcripts = Directory.GetFiles(folder, "*.jsonl").ToDictionary(x => Path.GetFileNameWithoutExtension(x), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
        var current = P(meta, "cliSessionId");
        if (!transcripts.Remove(current, out var currentBytes))
        {
            if (transcripts.Count != 1) throw new InvalidDataException(L.BackupNoCurrent);
            currentBytes = transcripts.Values.Single(); // backups made by version 2.0 hold one transcript
            transcripts.Clear();
        }
        return Package.Pack(metaBytes, currentBytes, P(meta, "cwd"), "", "", null, transcripts);
    }
}
