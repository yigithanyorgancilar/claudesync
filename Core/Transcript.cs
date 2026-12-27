using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClaudeSync;

/// <summary>
/// A Claude Code transcript (.jsonl). Conversation entries carry a top-level "uuid"; Claude also appends
/// uuid-less bookkeeping lines (custom-title, mode, bridge-session, last-prompt …) every time a session is
/// merely opened. Sync decisions compare the uuid sets so that opening a conversation never counts as a change.
/// </summary>
public sealed class Transcript
{
    public byte[] Bytes { get; }
    public HashSet<string> Ids { get; }
    public DateTimeOffset? LastEntryAt { get; }
    public string Sig { get; }

    private Transcript(byte[] bytes, HashSet<string> ids, DateTimeOffset? last)
    {
        Bytes = bytes; Ids = ids; LastEntryAt = last;
        Sig = Signature(ids);
    }

    /// <summary>Order-independent fingerprint of a set of entry ids.</summary>
    public static string Signature(IEnumerable<string> ids)
        => Hash(Encoding.UTF8.GetBytes(string.Join('\n', ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))));

    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <param name="trimPartialTail">Drop a final line that is still being written (no newline, not valid JSON).</param>
    public static Transcript Parse(byte[] bytes, bool trimPartialTail = false)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? last = null;
        var keep = bytes.Length;
        var start = 0;
        while (start < bytes.Length)
        {
            var rel = bytes.AsSpan(start).IndexOf((byte)'\n');
            var end = rel < 0 ? bytes.Length : start + rel;
            var line = bytes.AsSpan(start, end - start);
            if (line.Length > 0 && line[^1] == (byte)'\r') line = line[..^1];
            if (line.Trim((byte)' ').Length > 0)
            {
                if (TryRead(line, out var uuid, out var stamp))
                {
                    if (uuid is not null) ids.Add(uuid);
                    if (stamp is not null && (last is null || stamp > last)) last = stamp;
                }
                else if (rel < 0 && trimPartialTail) { keep = start; break; }
            }
            if (rel < 0) break;
            start = end + 1;
        }
        return new Transcript(keep == bytes.Length ? bytes : bytes[..keep], ids, last);
    }

    /// <summary>
    /// The entry ids of a transcript file, read line by line so that a large transcript is never held in memory
    /// whole. Same result as <see cref="Parse"/> with trimPartialTail (a half-written last line has no id).
    /// </summary>
    public static HashSet<string> ScanIds(string path)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        var filled = 0;
        void Line(ReadOnlySpan<byte> line)
        {
            if (line.Length > 0 && line[^1] == (byte)'\r') line = line[..^1];
            if (line.Trim((byte)' ').Length > 0 && TryRead(line, out var uuid, out _) && uuid is not null) ids.Add(uuid);
        }
        try
        {
            while (true)
            {
                var read = stream.Read(buffer, filled, buffer.Length - filled);
                if (read == 0) break;
                filled += read;
                var start = 0;
                while (buffer.AsSpan(start, filled - start).IndexOf((byte)'\n') is var nl && nl >= 0)
                {
                    Line(buffer.AsSpan(start, nl));
                    start += nl + 1;
                }
                if (start > 0)
                {
                    Buffer.BlockCopy(buffer, start, buffer, 0, filled - start);
                    filled -= start;
                }
                else if (filled == buffer.Length) // one line longer than the buffer (screenshots)
                {
                    var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    Buffer.BlockCopy(buffer, 0, bigger, 0, filled);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }
            }
            if (filled > 0) Line(buffer.AsSpan(0, filled));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return ids;
    }

    private static bool TryRead(ReadOnlySpan<byte> line, out string? uuid, out DateTimeOffset? stamp)
    {
        uuid = null; stamp = null;
        try
        {
            var reader = new Utf8JsonReader(line);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isUuid = reader.ValueTextEquals("uuid"u8);
                var isStamp = reader.ValueTextEquals("timestamp"u8);
                reader.Read();
                if (isUuid && reader.TokenType == JsonTokenType.String) uuid = reader.GetString();
                else if (isStamp && reader.TokenType == JsonTokenType.String
                    && DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) stamp = date;
                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.CurrentDepth != 0) return false;
            return !reader.Read();
        }
        catch (JsonException) { return false; }
    }

    // ---- Legacy content hash -------------------------------------------------------------------------
    // The server stores, and every client verifies, SHA-256 of the transcript with lines whose cwd/originCwd
    // equal the source folder rewritten to a placeholder. This must stay bit-for-bit what version 1 did.

    public const string Placeholder = "/claudesync/project";
    private static readonly string[] CwdKeys = ["cwd", "originCwd"];

    public static string LegacyHash(byte[] transcript, string cwd) => Hash(RewriteLines(transcript, value => value == cwd ? Placeholder : null));

    /// <summary>Moves a transcript to another project folder, including sub-folder cwd values.</summary>
    public static byte[] Relocate(byte[] transcript, string source, string target)
        => RewriteLines(transcript, value => RelocatePath(value, source, target) is var moved && moved != value ? moved : null);

    public static string RelocatePath(string value, string source, string target)
    {
        source = source.TrimEnd('\\', '/'); target = target.TrimEnd('\\', '/');
        if (source.Length == 0) return value;
        if (value.Equals(source, StringComparison.OrdinalIgnoreCase)) return target;
        if (value.Length > source.Length && value.StartsWith(source, StringComparison.OrdinalIgnoreCase) && value[source.Length] is '\\' or '/')
            return target + value[source.Length..];
        return value;
    }

    /// <summary>Rewrites the cwd/originCwd values of each line. Works on the UTF-8 bytes line by line: lines
    /// without those keys are copied as they are, so a large transcript is not turned into one huge string.</summary>
    private static byte[] RewriteLines(byte[] data, Func<string, string?> rewrite)
    {
        using var output = new MemoryStream(data.Length + 1024);
        var start = 0;
        while (start < data.Length)
        {
            var rel = data.AsSpan(start).IndexOf((byte)'\n');
            var end = rel < 0 ? data.Length : start + rel + 1; // line including its ending
            var line = data.AsSpan(start, end - start);
            var ending = line.EndsWith("\r\n"u8) ? 2 : line.EndsWith("\n"u8) ? 1 : 0;
            var core = line[..^ending];
            byte[]? replaced = null;
            if (core.Length > 0 && (core.IndexOf("\"cwd\""u8) >= 0 || core.IndexOf("\"originCwd\""u8) >= 0))
            {
                var node = JsonNode.Parse(core) ?? throw new InvalidDataException("Invalid transcript line");
                var changed = false;
                if (node is JsonObject obj)
                    foreach (var key in CwdKeys)
                        if (obj[key] is JsonValue value && value.TryGetValue<string>(out var current) && rewrite(current) is { } next)
                        { obj[key] = next; changed = true; }
                if (changed) replaced = Encoding.UTF8.GetBytes(node.ToJsonString(Store.CompactJson));
            }
            if (replaced is null) output.Write(line);
            else { output.Write(replaced); output.Write(line[^ending..]); }
            start = end;
        }
        return output.ToArray();
    }
}

/// <summary>
/// The zip shared with version 1: manifest.json, session.json, transcript.jsonl — plus, since 2.1, one
/// prior/&lt;cliSessionId&gt;.jsonl per earlier transcript of the conversation. Claude Desktop starts a new
/// transcript when a conversation is rewound and keeps the old ones listed in priorCliSessionIds.
///
/// Version 2 (2.2) is used only when the transcripts are too big for one upload. Conversations full of
/// screenshots are mostly base64 image data, and the same image is repeated in several entries. Every long
/// base64 run is replaced by "@@csb:&lt;sha256&gt;@@" and stored once in the cloud as a separate blob; the manifest
/// lists the blobs, and its sha256 values are those of the restored files, so a wrong blob is detected.
/// </summary>
public sealed record Package(JsonNode Manifest, byte[] MetaBytes, JsonNode Meta, byte[] TranscriptBytes, IReadOnlyDictionary<string, byte[]> Prior)
{
    public const string Format = "claudesync-poc";
    /// <summary>Shortest base64 run stored as a blob (images are far longer; ordinary text never gets here).</summary>
    public const int MinBlobChars = 16 * 1024;
    private const string MarkerStart = "@@csb:";
    private static readonly byte[] Marker = Encoding.ASCII.GetBytes(MarkerStart);
    private const int MarkerLength = 6 + 64 + 2;

    public string SessionId => Manifest["sessionId"]?.ToString() ?? "";
    public string CliSessionId => Manifest["cliSessionId"]?.ToString() ?? "";
    public string SourceCwd => Manifest["sourceCwd"]?.ToString() ?? "";
    public string Replaces => Manifest["replaces"]?.ToString() ?? "";

    /// <summary>Every transcript of the conversation, current first.</summary>
    public IEnumerable<byte[]> Transcripts => Prior.Values.Prepend(TranscriptBytes);

    private static readonly Regex PriorEntry = new(@"^prior/(?<id>[0-9a-fA-F-]{36})\.jsonl$", RegexOptions.Compiled);
    private static readonly Regex BlobId = new("^[0-9a-f]{64}$", RegexOptions.Compiled);

    /// <param name="replaces">Cloud version the user deliberately overrode (conflict resolved with "keep this device").</param>
    /// <param name="blobs">If given, long base64 runs are moved out of the transcripts into this dictionary (version 2).</param>
    public static byte[] Pack(byte[] metaBytes, byte[] transcript, string cwd, string projectSlug, string parentHash,
        string? replaces = null, IReadOnlyDictionary<string, byte[]>? prior = null, Dictionary<string, byte[]>? blobs = null)
    {
        prior ??= new Dictionary<string, byte[]>();
        // A transcript that already contains the marker text could not be restored exactly: keep it whole.
        if (blobs is not null && prior.Values.Prepend(transcript).Any(x => x.AsSpan().IndexOf(Marker) >= 0)) blobs = null;
        var meta = JsonNode.Parse(metaBytes) ?? throw new InvalidDataException("Empty session metadata");
        var hashes = new JsonObject { ["session.json"] = Transcript.Hash(metaBytes), ["transcript.jsonl"] = Transcript.Hash(transcript) };
        foreach (var (id, bytes) in prior) hashes[$"prior/{id}.jsonl"] = Transcript.Hash(bytes);
        var stored = blobs is null ? transcript : Extract(transcript, blobs);
        var storedPrior = prior.ToDictionary(x => x.Key, x => blobs is null ? x.Value : Extract(x.Value, blobs));
        var manifest = new JsonObject
        {
            ["format"] = Format, ["version"] = blobs is { Count: > 0 } ? 2 : 1, ["sessionId"] = meta["sessionId"]?.ToString(),
            ["cliSessionId"] = meta["cliSessionId"]?.ToString(), ["sourceCwd"] = cwd,
            ["sourceProjectSlug"] = projectSlug,
            ["parentHash"] = parentHash.Length == 64 ? parentHash : new string('0', 64),
            ["sha256"] = hashes
        };
        if (blobs is { Count: > 0 }) manifest["blobs"] = new JsonArray(blobs.Keys.Order(StringComparer.Ordinal).Select(x => (JsonNode)x).ToArray());
        if (replaces is { Length: > 0 }) manifest["replaces"] = replaces;
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            static void Put(ZipArchive z, string name, byte[] content) { using var s = z.CreateEntry(name, CompressionLevel.Optimal).Open(); s.Write(content); }
            Put(zip, "manifest.json", Encoding.UTF8.GetBytes(manifest.ToJsonString()));
            Put(zip, "session.json", metaBytes);
            Put(zip, "transcript.jsonl", stored);
            foreach (var (id, bytes) in storedPrior) Put(zip, $"prior/{id}.jsonl", bytes);
        }
        return stream.ToArray();
    }

    private static bool IsBase64(byte b) => b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'+' or (byte)'/';

    /// <summary>Replaces each base64 run of at least <see cref="MinBlobChars"/> characters with a marker.</summary>
    private static byte[] Extract(byte[] data, Dictionary<string, byte[]> blobs)
    {
        using var output = new MemoryStream(data.Length / 4);
        var copied = 0;
        var i = 0;
        while (i < data.Length)
        {
            if (!IsBase64(data[i])) { i++; continue; }
            var start = i;
            while (i < data.Length && IsBase64(data[i])) i++;
            var end = i;
            for (var pad = 0; pad < 2 && end < data.Length && data[end] == (byte)'='; pad++) end++;
            if (end - start < MinBlobChars) continue;
            var run = data[start..end];
            var id = Transcript.Hash(run);
            blobs.TryAdd(id, run);
            output.Write(data, copied, start - copied);
            output.Write(Encoding.ASCII.GetBytes(MarkerStart + id + "@@"));
            copied = i = end;
        }
        output.Write(data, copied, data.Length - copied);
        return output.ToArray();
    }

    private static byte[] Restore(byte[] data, Func<string, byte[]> blob)
    {
        if (data.AsSpan().IndexOf(Marker) < 0) return data;
        using var output = new MemoryStream(data.Length * 4);
        var copied = 0;
        while (true)
        {
            var at = data.AsSpan(copied).IndexOf(Marker);
            if (at < 0) break;
            at += copied;
            if (at + MarkerLength > data.Length || data[at + MarkerLength - 2] != (byte)'@' || data[at + MarkerLength - 1] != (byte)'@')
                throw new InvalidDataException(L.PackageNotVerified);
            var id = Encoding.ASCII.GetString(data, at + Marker.Length, 64);
            if (!BlobId.IsMatch(id)) throw new InvalidDataException(L.PackageNotVerified);
            output.Write(data, copied, at - copied);
            output.Write(blob(id));
            copied = at + MarkerLength;
        }
        output.Write(data, copied, data.Length - copied);
        return output.ToArray();
    }

    /// <summary>The blobs a package needs before it can be unpacked (none for version 1).</summary>
    public static IReadOnlyList<string> BlobsOf(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException(L.InvalidPackage);
        using var input = entry.Open();
        var manifest = JsonNode.Parse(input);
        var ids = (manifest?["blobs"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").ToArray();
        if (ids.Any(x => !BlobId.IsMatch(x))) throw new InvalidDataException(L.InvalidPackage);
        return ids;
    }

    /// <param name="blob">Supplies a blob listed by <see cref="BlobsOf"/>; required for version 2 packages.</param>
    public static Package Unpack(byte[] bytes, Func<string, byte[]>? blob = null)
    {
        using var stream = new MemoryStream(bytes);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var names = zip.Entries.Select(x => x.FullName).ToArray();
        string[] required = ["manifest.json", "session.json", "transcript.jsonl"];
        if (required.Any(x => !names.Contains(x)) || names.Except(required).Any(x => !PriorEntry.IsMatch(x)) || names.Distinct().Count() != names.Length)
            throw new InvalidDataException(L.InvalidPackage);
        byte[] Read(string name)
        {
            var entry = zip.GetEntry(name)!;
            if (entry.Length > 500L * 1024 * 1024) throw new InvalidDataException(L.PackageTooLarge);
            using var input = entry.Open(); using var output = new MemoryStream(); input.CopyTo(output); return output.ToArray();
        }
        var manifest = JsonNode.Parse(Read("manifest.json")) ?? throw new InvalidDataException(L.EmptyManifest);
        string P(JsonNode? n, string k) => n?[k]?.ToString() ?? "";
        var version = P(manifest, "version");
        if (P(manifest, "format") != Format || version is not ("1" or "2")) throw new InvalidDataException(L.PackageNotVerified);
        var listed = (manifest["blobs"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        byte[] Blob(string id)
        {
            if (!listed.Contains(id) || blob is null) throw new InvalidDataException(L.PackageNotVerified);
            return blob(id);
        }
        byte[] Content(string name) => version == "2" ? Restore(Read(name), Blob) : Read(name);
        var metaBytes = Read("session.json");
        var transcript = Content("transcript.jsonl");
        if (P(manifest["sha256"], "session.json") != Transcript.Hash(metaBytes)
            || P(manifest["sha256"], "transcript.jsonl") != Transcript.Hash(transcript)) throw new InvalidDataException(L.PackageNotVerified);
        var prior = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Where(x => PriorEntry.IsMatch(x)))
        {
            var content = Content(name);
            if (P(manifest["sha256"], name) != Transcript.Hash(content)) throw new InvalidDataException(L.PackageNotVerified);
            prior[PriorEntry.Match(name).Groups["id"].Value] = content;
        }
        var meta = JsonNode.Parse(metaBytes) ?? throw new InvalidDataException(L.EmptySession);
        if (P(meta, "sessionId") != P(manifest, "sessionId") || P(meta, "cliSessionId") != P(manifest, "cliSessionId")
            || !Guid.TryParse(P(meta, "cliSessionId"), out _)) throw new InvalidDataException(L.PackageOtherConversation);
        return new Package(manifest, metaBytes, meta, transcript, prior);
    }
}
