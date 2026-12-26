using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PixelRect = System.Drawing.Rectangle;
using Screen = System.Windows.Forms.Screen;

sealed class Track
{
    public PlayerKind Player;
    public string PlayerId;
    public string Title, Artist, Album, Cover;
    public long Position, Duration;
    public bool Playing;
    string simplifiedLabel;
    public string Key { get { return Player + "\t" + PlayerId + "\t" + Title + "\t" + Artist + "\t" + Album + "\t" + Duration + "\t" + Cover; } }
    public string LeadArtist { get { return Artist.Split(new[] { ", " }, StringSplitOptions.None)[0]; } }

    public string DisplayLabel(bool simplify)
    {
        string label = Title + "  ·  " + Artist;
        if (!simplify) return label;
        return simplifiedLabel ?? (simplifiedLabel = ChineseText.Simplify(label));
    }
}

sealed class PlaybackTimeline
{
    double anchor, sampledAt, advancedAt, rate;
    long previousPosition;
    bool ready, playing, wholeSeconds;

    public double Position(double now)
    {
        double position = anchor + (playing ? Math.Min(1200, Math.Max(0, now - sampledAt)) * rate : 0);
        return wholeSeconds ? Math.Min(position, previousPosition + 1000.0) : position;
    }

    public void Update(Track track, double now, bool changed)
    {
        if (track == null)
        {
            ready = false;
            return;
        }

        double predicted = Position(now);
        wholeSeconds = track.Player == PlayerKind.Sonora;
        if (wholeSeconds)
        {
            // Sonora floors position to seconds. Only the edge of a second provides
            // a new clock sample. Repeated readings mustn't rewind the colour fill.
            bool resetClock = !ready || changed || track.Position < previousPosition
                || track.Position > previousPosition + 1000;
            if (resetClock || !playing)
                anchor = resetClock || track.Position != previousPosition ? track.Position : predicted;
            else if (track.Position == previousPosition)
                anchor = predicted;
            else
            {
                double edge = track.Position + Math.Min(150, (now - sampledAt) / 2);
                anchor = Math.Max(predicted, edge);
            }
            rate = 1;
            sampledAt = now;
            previousPosition = track.Position;
            playing = track.Playing;
            ready = true;
            return;
        }
        double error = track.Position - predicted;
        bool advanced = track.Position != previousPosition;
        bool jumped = advanced && (track.Position < previousPosition - 120 || Math.Abs(error) > 450);
        bool reset = !ready || changed || playing != track.Playing || jumped;
        if (reset || advanced) advancedAt = now;

        anchor = reset || !track.Playing ? track.Position : predicted;
        // Correct small discrepancies by changing speed briefly so the colour edge never moves backwards.
        double targetRate = 1 + Math.Max(-0.15, Math.Min(0.15, error / 2200));
        if (reset) rate = 1;
        else if (now - advancedAt > 950) rate = 0;
        else rate = rate == 0 ? targetRate : (rate + targetRate) / 2;
        sampledAt = now;
        previousPosition = track.Position;
        playing = track.Playing;
        ready = true;
    }
}

sealed class Line
{
    string simplified;
    int[] simplifiedOffsets;
    public long? at_ms { get; set; }
    public string text { get; set; }
    public List<Segment> Segments { get; set; }

    public string DisplayText(bool simplify)
    {
        if (!simplify) return text;
        return simplified ?? (simplified = ChineseText.Simplify(text, Segments != null, out simplifiedOffsets));
    }

    public int DisplayOffset(int sourceOffset, bool simplify)
    {
        return simplify && simplifiedOffsets != null ? simplifiedOffsets[sourceOffset] : sourceOffset;
    }
}

static class ChineseText
{
    static readonly Lazy<DictionaryData> OpenCc = new Lazy<DictionaryData>(() => new DictionaryData());

    public static string Simplify(string text)
    {
        int[] unused;
        return Simplify(text, false, out unused);
    }

    public static string Simplify(string text, bool keepOffsets, out int[] offsets)
    {
        offsets = null;
        if (string.IsNullOrEmpty(text) || !text.Any(IsHanCandidate)) return text ?? "";
        var dictionary = OpenCc.Value;
        var result = new StringBuilder(text.Length);
        if (keepOffsets) offsets = new int[text.Length + 1];
        for (int i = 0; i < text.Length;)
        {
            string mapped = null;
            int length = 1;
            if (IsHanCandidate(text[i]))
            {
                for (int size = Math.Min(dictionary.MaxKeyLength, text.Length - i); size >= 1; size--)
                {
                    if (!dictionary.Values.TryGetValue(text.Substring(i, size), out mapped)) continue;
                    length = size;
                    break;
                }
            }
            if (offsets != null)
            {
                int replacementLength = mapped == null ? length : mapped.Length;
                for (int j = 0; j < length; j++)
                    offsets[i + j] = result.Length + j * replacementLength / length;
            }
            if (mapped == null) result.Append(text[i]);
            else result.Append(mapped);
            i += length;
        }
        if (offsets != null) offsets[text.Length] = result.Length;
        return result.ToString();
    }

    static bool IsHanCandidate(char c)
    {
        return (c >= '\u3400' && c <= '\u9FFF') || (c >= '\uF900' && c <= '\uFAFF') || char.IsHighSurrogate(c);
    }

    sealed class DictionaryData
    {
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly int MaxKeyLength;

        public DictionaryData()
        {
            // OpenCC 1.2.0 t2s dictionaries, with phrase matches preferred over single characters.
            foreach (var name in new[] { "OpenCC.TSCharacters", "OpenCC.TSPhrases" })
            {
                using (var stream = typeof(ChineseText).Assembly.GetManifestResourceStream(name))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string row;
                    while ((row = reader.ReadLine()) != null)
                    {
                        if (row.Length == 0 || row[0] == '#') continue;
                        int tab = row.IndexOf('\t');
                        if (tab < 1 || tab == row.Length - 1) continue;
                        var key = row.Substring(0, tab);
                        int nextValue = row.IndexOf(' ', tab + 1);
                        var value = nextValue < 0 ? row.Substring(tab + 1) : row.Substring(tab + 1, nextValue - tab - 1);
                        Values[key] = value;
                        MaxKeyLength = Math.Max(MaxKeyLength, key.Length);
                    }
                }
            }
        }
    }
}

sealed class Segment
{
    public long At;
    public int Start;
}

sealed class Lyrics
{
    internal string CacheSignature;
    public List<Line> lines { get; set; }
    public bool synced { get; set; }
    public bool instrumental { get; set; }
    public string Source { get; set; }
}

sealed class Cache { public Lyrics found { get; set; } }
sealed class Play { public HistoryTrack track { get; set; } }
sealed class SavedSession { public string last_context { get; set; } public string last_track { get; set; } }
sealed class PlaylistManifest { public int version { get; set; } public ulong data_file { get; set; } }
sealed class PlaylistRow { public HistoryTrack item { get; set; } }
sealed class HistoryTrack
{
    public string id { get; set; }
    public string uri { get; set; }
    public string name { get; set; }
    public long duration_ms { get; set; }
    public Artist[] artists { get; set; }
    public Album album { get; set; }
}
sealed class Artist { public string name { get; set; } }
sealed class Album
{
    public string name { get; set; }
    public Cover[] images { get; set; }
}
sealed class Cover { public string url { get; set; } }
sealed class Lrc
{
    public string trackName { get; set; }
    public string artistName { get; set; }
    public string albumName { get; set; }
    public double duration { get; set; }
    public bool instrumental { get; set; }
    public string syncedLyrics { get; set; }
    public string plainLyrics { get; set; }
}

static class Spotifast
{
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string Root = Path.Combine(Local, @"paolino\spotifast");
    static readonly string Executable = Path.Combine(Local, @"Programs\Spotifast\spotifast.exe");

    public static void Send(string command)
    {
        if (command != "previous" && command != "play-pause" && command != "next")
            throw new ArgumentException("Unknown playback command.", "command");
        if (!File.Exists(Executable)) throw new IOException("找不到 Spotifast，请先安装并启动。");
        var start = new ProcessStartInfo(Executable, command)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using (var process = Process.Start(start))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(2000))
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
                throw new IOException("Spotifast 暂未响应播放控制。");
            }
            if (!Task.WaitAll(new Task[] { output, error }, 200) || process.ExitCode != 0)
                throw new IOException("播放控制失败，请确认 Spotifast 已启动。");
        }
    }

    public static Track Read()
    {
        if (!File.Exists(Executable)) return null;
        var start = new ProcessStartInfo(Executable, "now-playing --raw")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        };
        using (var process = Process.Start(start))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(1500))
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
                return null;
            }
            if (process.ExitCode != 0 || !output.Wait(200)) return null;
            var fields = output.Result.TrimEnd('\r', '\n').Split('\t');
            long position, duration;
            if (fields.Length < 10 || (fields[0] != "playing" && fields[0] != "paused")
                || !long.TryParse(fields[4], out position) || !long.TryParse(fields[5], out duration)) return null;
            return new Track
            {
                Playing = fields[0] == "playing", Title = fields[1], Artist = fields[2],
                Album = fields[3], Position = position, Duration = duration, Cover = fields[9]
            };
        }
    }
}

static class Lookup
{
    static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    static readonly Regex Stamp = new Regex(@"\[(\d{1,4}):([0-5]\d)(?:[.:](\d{1,3}))?\]");
    static readonly Regex InlineStamp = new Regex(@"<(\d{1,4}):([0-5]\d)(?:[.:](\d{1,3}))?>");
    static readonly Regex Offset = new Regex(@"\[offset:([+-]?\d+)\]", RegexOptions.IgnoreCase);
    static readonly Regex TrackId = new Regex(@"^[a-zA-Z0-9]{22}$");
    static readonly Regex Whitespace = new Regex(@"\s+");
    static readonly Regex BilingualTitle = new Regex(@"^(?<title>.*[\u3400-\u9FFF].*?)\s*\((?<alias>[A-Za-z][A-Za-z0-9 &'’.,!?-]*)\)$");

    static Lookup()
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Spotifast-Lyrics-HUD/1.0");
    }

    static JavaScriptSerializer Json()
    {
        return new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
    }

    public static async Task<Lyrics> Find(Track track, CancellationToken token, IProgress<Lyrics> progress = null,
        Func<Track, Lyrics> localReader = null)
    {
        var available = localReader == null ? ReadLocal(track) : localReader(track);
        // Sonora manages its own lyric providers and disabled state. Keep its
        // metadata local even if it has not finished loading the selected lyrics.
        if (track.Player == PlayerKind.Sonora) return available;
        if (available != null || string.IsNullOrWhiteSpace(track.Artist) || track.Duration <= 0) return available;
        if (available == null) available = await FindExact(track, token).ConfigureAwait(false);
        if (available == null || IsTimed(available) || string.IsNullOrWhiteSpace(track.Album)) return available;

        if (progress != null) progress.Report(available);
        try
        {
            return await FindAlternate(track, available, token).ConfigureAwait(false) ?? available;
        }
        catch (HttpRequestException) { return available; }
        catch (TaskCanceledException) { token.ThrowIfCancellationRequested(); return available; }
    }

    static bool IsTimed(Lyrics lyrics)
    {
        return lyrics != null && (lyrics.synced || lyrics.instrumental);
    }

    static async Task<Lyrics> FindExact(Track track, CancellationToken token)
    {
        string query = "track_name=" + Uri.EscapeDataString(track.Title)
            + "&artist_name=" + Uri.EscapeDataString(track.LeadArtist);
        var exact = await Get<Lrc>("/get?" + query + "&album_name="
            + Uri.EscapeDataString(track.Album) + "&duration="
            + (track.Duration / 1000.0).ToString("0", CultureInfo.InvariantCulture), token).ConfigureAwait(false);
        var first = ConvertRecord(exact);
        if (first != null && (first.synced || first.instrumental)) return first;

        Lrc[] records;
        try { records = await Get<Lrc[]>("/search?" + query, token).ConfigureAwait(false); }
        catch (HttpRequestException) { if (first != null) return first; throw; }
        catch (TaskCanceledException) { if (first != null && !token.IsCancellationRequested) return first; throw; }
        var candidates = (records ?? new Lrc[0])
            .Where(r => Math.Abs(r.duration * 1000 - track.Duration) <= 5000
                && Same(r.trackName, track.Title)
                && (Same(r.artistName, track.Artist) || Same(r.artistName, track.LeadArtist)))
            .OrderBy(r => !Same(Whitespace.Replace(r.albumName ?? "", ""), Whitespace.Replace(track.Album, "")))
            .ThenBy(r => Math.Abs(r.duration * 1000 - track.Duration))
            .Select(ConvertRecord).Where(r => r != null).ToList();
        return candidates.FirstOrDefault(r => r.synced) ?? first ?? candidates.FirstOrDefault();
    }

    static async Task<Lyrics> FindAlternate(Track track, Lyrics plain, CancellationToken token)
    {
        string title = ShortTitle(track.Title);
        string normalizedTitle = Normalized(title);
        string album = Whitespace.Replace(track.Album, "");
        var candidates = await Get<Lrc[]>("/search?track_name=" + Uri.EscapeDataString(title), token).ConfigureAwait(false);
        return (candidates ?? new Lrc[0])
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.syncedLyrics)
                && Math.Abs(candidate.duration * 1000 - track.Duration) <= 2000
                && Same(Whitespace.Replace(candidate.albumName ?? "", ""), album)
                && Normalized(ShortTitle(candidate.trackName)) == normalizedTitle)
            .OrderBy(candidate => !Same(candidate.artistName, track.LeadArtist))
            .ThenBy(candidate => Math.Abs(candidate.duration * 1000 - track.Duration))
            .Select(ConvertRecord)
            .FirstOrDefault(candidate => candidate != null && candidate.synced && LyricsAgree(plain, candidate));
    }

    static string ShortTitle(string title)
    {
        var match = BilingualTitle.Match(title ?? "");
        return match.Success ? match.Groups["title"].Value.Trim() : (title ?? "").Trim();
    }

    static string Normalized(string text)
    {
        string simplified = ChineseText.Simplify(text);
        return new string(simplified.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    static bool LyricsAgree(Lyrics plain, Lyrics timed)
    {
        var original = Trigrams(plain);
        var candidate = Trigrams(timed);
        int total = Math.Max(original.Values.Sum(), candidate.Values.Sum());
        if (total < 30) return false;
        int matching = 0;
        foreach (var entry in original)
        {
            int count;
            if (candidate.TryGetValue(entry.Key, out count)) matching += Math.Min(count, entry.Value);
        }
        return matching >= total * 0.75;
    }

    static Dictionary<string, int> Trigrams(Lyrics lyrics)
    {
        var text = Normalized(string.Concat(lyrics.lines.Select(line => line.text)));
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i + 2 < text.Length; i++)
        {
            string gram = text.Substring(i, 3);
            int count;
            counts.TryGetValue(gram, out count);
            counts[gram] = count + 1;
        }
        return counts;
    }

    static async Task<T> Get<T>(string path, CancellationToken token) where T : class
    {
        using (var response = await Http.GetAsync("https://lrclib.net/api" + path, token).ConfigureAwait(false))
        {
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            return Json().Deserialize<T>(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
    }

    static bool Same(string a, string b)
    {
        return string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static Lyrics ReadLocal(Track track)
    {
        if (track.Player == PlayerKind.Sonora) return Sonora.ReadLyrics(track);
        return ReadLocal(track, Spotifast.Root);
    }

    internal static Lyrics ReadLocal(Track track, string root)
    {
        var history = ReadJson<Play[]>(Path.Combine(root, @"data\history.json"));
        var session = ReadJson<SavedSession>(Path.Combine(root, @"data\session.json"));
        string expectedId = null;
        const string trackPrefix = "spotify:track:";
        if (session != null && session.last_track != null && session.last_track.StartsWith(trackPrefix, StringComparison.Ordinal)
            && TrackId.IsMatch(session.last_track.Substring(trackPrefix.Length)))
            expectedId = session.last_track.Substring(trackPrefix.Length);
        var matching = MatchTracks(track, (history ?? new Play[0]).Where(p => p != null).Select(p => p.track), expectedId);
        // New songs enter Spotifast's history only after about 30 seconds.
        // The current playlist already has full metadata; match it just as strictly.
        if (matching.Count == 0) matching = MatchTracks(track, ReadPlaylistTracks(root), expectedId);
        // Radio/autoplay may leave last_context pointing at a playlist without this song.
        if (matching.Count == 0) matching = MatchTracks(track, ReadPlaylistTracks(root, true), expectedId);
        string cache = Path.Combine(root, @"cache\lyrics");
        var ids = matching.Where(t => t.id != null && TrackId.IsMatch(t.id)
            && t.uri == "spotify:track:" + t.id).Select(t => t.id).Distinct().ToList();
        if (ids.Count == 1)
        {
            var found = ReadSpotifyCache(cache, ids[0]);
            if (found != null) return found;
        }

        var artist = matching.Select(t => t.artists.FirstOrDefault()).Where(a => a != null)
            .Select(a => a.name).FirstOrDefault() ?? track.LeadArtist;
        var key = string.Join("|", artist, track.Title, track.Album, track.Duration.ToString(CultureInfo.InvariantCulture));
        string hash;
        using (var sha = SHA1.Create())
            hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "").ToLowerInvariant();
        var cached = ReadCached(Path.Combine(cache, hash + ".json"), "Spotifast 缓存 · LRCLIB");
        return cached;
    }

    static Lyrics ReadSpotifyCache(string directory, string id)
    {
        string current = Path.Combine(directory, "spotify-v2-" + id + ".json");
        string legacy = Path.Combine(directory, "spotify-" + id + ".json");
        var record = ReadJson<Cache>(current);
        // A fresh v2 negative result overrides the legacy file, as in Spotifast.
        if (record != null && FreshCache(current)) return CleanCached(record, current, "Spotifast 缓存 · Spotify");
        var before = ReadCached(legacy, "Spotifast 缓存 · Spotify");
        if (before != null && FreshCache(legacy)) return before;
        return CleanCached(record, current, "Spotifast 缓存 · Spotify") ?? before;
    }

    static bool FreshCache(string path)
    {
        return DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(30);
    }

    static List<HistoryTrack> MatchTracks(Track track, IEnumerable<HistoryTrack> tracks, string expectedId)
    {
        return tracks
            .Where(t => t != null && t.album != null && t.artists != null
                && t.name == track.Title && t.album.name == track.Album && t.duration_ms == track.Duration
                && t.artists.All(a => a != null)
                && (string.Join(", ", t.artists.Select(a => a.name)) == track.Artist
                    // Artist names can be localized; only relax this with the saved
                    // track ID plus exact title, album, duration and nonempty artwork.
                    || (t.id == expectedId && !string.IsNullOrEmpty(expectedId) && !string.IsNullOrEmpty(track.Cover)))
                && (string.IsNullOrEmpty(track.Cover)
                    || (t.album.images ?? new Cover[0]).Any(i => i != null && i.url == track.Cover)))
            .ToList();
    }

    static IEnumerable<HistoryTrack> ReadPlaylistTracks(string root, bool all = false)
    {
        var session = ReadJson<SavedSession>(Path.Combine(root, @"data\session.json"));
        const string prefix = "spotify:playlist:";
        if (!all && (session == null || session.last_context == null || !session.last_context.StartsWith(prefix, StringComparison.Ordinal)))
            return new HistoryTrack[0];
        string id = all ? null : session.last_context.Substring(prefix.Length);
        if (!all && !TrackId.IsMatch(id)) return new HistoryTrack[0];
        var tracks = new List<HistoryTrack>();
        try
        {
            string playlists = Path.Combine(root, @"cache\playlists");
            if (!Directory.Exists(playlists)) return tracks;
            foreach (string account in Directory.GetDirectories(playlists))
            {
                var manifests = all ? Directory.GetFiles(account, "*.manifest.json")
                    : new[] { Path.Combine(account, id + ".manifest.json") };
                foreach (string path in manifests)
                {
                    string playlistId = Path.GetFileName(path).Replace(".manifest.json", "");
                    if (!TrackId.IsMatch(playlistId)) continue;
                    var manifest = ReadJson<PlaylistManifest>(path);
                    if (manifest == null || manifest.version != 2) continue;
                    string file = playlistId + ".rows." + manifest.data_file.ToString("x16", CultureInfo.InvariantCulture);
                    var rows = ReadJson<PlaylistRow[]>(Path.Combine(account, file));
                    if (rows != null) tracks.AddRange(rows.Where(r => r != null).Select(r => r.item));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return tracks;
    }

    static Lyrics ReadCached(string path, string source)
    {
        var record = ReadJson<Cache>(path);
        return CleanCached(record, path, source);
    }

    internal static Lyrics CleanCached(Cache record, string path, string source)
    {
        var lyrics = record == null ? null : record.found;
        if (lyrics == null || lyrics.lines == null) return null;
        lyrics.lines = lyrics.lines.Where(l => l != null).ToList();
        if (!lyrics.instrumental && !lyrics.lines.Any(l => !string.IsNullOrWhiteSpace(l.text))) return null;
        lyrics.synced = lyrics.synced && lyrics.lines.All(l => l.at_ms.HasValue);
        if (lyrics.synced) lyrics.lines = lyrics.lines.OrderBy(l => l.at_ms).ToList();
        else lyrics.lines = lyrics.lines.Where(l => !string.IsNullOrWhiteSpace(l.text)).ToList();
        lyrics.Source = source;
        using (var sha = SHA1.Create())
            lyrics.CacheSignature = path + ":" + Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(Json().Serialize(lyrics))));
        return lyrics;
    }

    static T ReadJson<T>(string path) where T : class
    {
        try
        {
            if (File.Exists(path)) return Json().Deserialize<T>(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return null;
    }

    static Lyrics ConvertRecord(Lrc record)
    {
        if (record == null) return null;
        var synced = ParseLrc(record.syncedLyrics, "LRCLIB", record.instrumental);
        if (synced != null || string.IsNullOrWhiteSpace(record.plainLyrics)) return synced;
        return new Lyrics
        {
            Source = "LRCLIB",
            lines = record.plainLyrics.Split('\n').Where(row => !string.IsNullOrWhiteSpace(row))
                .Select(row => new Line { text = row.Trim() }).ToList()
        };
    }

    public static Lyrics ParseLrc(string lrc, string source, bool instrumental = false)
    {
        var lines = new List<Line>();
        if (!string.IsNullOrWhiteSpace(lrc))
        {
            int offset;
            int.TryParse(Offset.Match(lrc).Groups[1].Value, out offset);
            foreach (var row in lrc.Split('\n'))
            {
                var stamps = new List<Match>();
                int headerEnd = 0;
                for (var stamp = Stamp.Match(row); stamp.Success && stamp.Index == headerEnd; stamp = stamp.NextMatch())
                {
                    stamps.Add(stamp);
                    headerEnd += stamp.Length;
                }
                if (stamps.Count == 0) continue;
                var last = stamps[stamps.Count - 1];
                var content = row.Substring(last.Index + last.Length).Trim();
                var inline = InlineStamp.Matches(content);
                var segments = new List<Segment>();
                var plain = new StringBuilder();
                int from = 0;
                foreach (Match tag in inline)
                {
                    plain.Append(content, from, tag.Index - from);
                    segments.Add(new Segment { At = Timestamp(tag, offset), Start = plain.Length });
                    from = tag.Index + tag.Length;
                }
                plain.Append(content, from, content.Length - from);
                foreach (Match stamp in stamps)
                {
                    lines.Add(new Line
                    {
                        at_ms = Timestamp(stamp, offset), text = plain.ToString(),
                        Segments = stamps.Count == 1 && segments.Count > 0
                            && segments.SequenceEqual(segments.OrderBy(s => s.At)) ? segments : null
                    });
                }
            }
        }
        bool timed = lines.Any(l => !string.IsNullOrWhiteSpace(l.text));
        if (!timed && !instrumental) return null;
        return new Lyrics
        {
            Source = source, synced = timed, instrumental = instrumental,
            lines = lines.OrderBy(l => l.at_ms).ToList()
        };
    }

    static long Timestamp(Match stamp, int offset)
    {
        long minutes = long.Parse(stamp.Groups[1].Value);
        long seconds = long.Parse(stamp.Groups[2].Value);
        long fraction = long.Parse(stamp.Groups[3].Value.PadRight(3, '0'));
        return Math.Max(0, minutes * 60000 + seconds * 1000 + fraction - offset);
    }
}

sealed class Preferences
{
    public static string LoadError;
    static readonly string DirectoryPath = Path.GetDirectoryName(typeof(Preferences).Assembly.Location);
    static readonly string FilePath = Path.Combine(DirectoryPath, "settings.json");
    static readonly string LegacyPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpotifastLyricsHud", "settings.json");

    static Preferences() { }

    public int Background { get; set; }
    public int FontSize { get; set; }
    public int OffsetMs { get; set; }
    public bool Karaoke { get; set; }
    public bool Preview { get; set; }
    public string BackgroundColor { get; set; }
    public string TextColor { get; set; }
    public string HighlightColor { get; set; }
    public string BorderColor { get; set; }
    public string FontName { get; set; }
    public string TitleFontName { get; set; }
    public int BorderWidth { get; set; }
    public int CornerRadius { get; set; }
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public int? WindowLeft { get; set; }
    public int? WindowBottom { get; set; }
    public int TitleFontSize { get; set; }
    public bool SimplifiedLyrics { get; set; }
    public bool Locked { get; set; }
    public PlayerKind? PreferredPlayer { get; set; }

    public Preferences()
    {
        Background = 93;
        FontSize = 27;
        Karaoke = true;
        Preview = true;
        BackgroundColor = "#151B22";
        TextColor = "#F6FAFC";
        HighlightColor = "#9AE5BD";
        BorderColor = "#34404A";
        FontName = "Microsoft YaHei UI";
        BorderWidth = 1;
        CornerRadius = 16;
        WindowWidth = 700;
        TitleFontSize = 16;
        SimplifiedLyrics = true;
    }

    public static Preferences Load()
    {
        LoadError = null;
        Preferences loaded = null;
        try
        {
            if (File.Exists(FilePath))
                return new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(FilePath)) ?? new Preferences();
            if (File.Exists(LegacyPath))
            {
                loaded = new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(LegacyPath));
                if (loaded != null)
                {
                    loaded.Save();
                    return loaded;
                }
            }
        }
        catch (IOException error) { LoadError = error.ToString(); }
        catch (UnauthorizedAccessException error) { LoadError = error.ToString(); }
        catch (ArgumentException error) { LoadError = error.ToString(); }
        catch (InvalidOperationException error) { LoadError = error.ToString(); }
        return loaded ?? new Preferences();
    }

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, new JavaScriptSerializer().Serialize(this));
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
            else
            {
                try { File.Move(temp, FilePath); }
                catch (IOException)
                {
                    if (!File.Exists(FilePath)) throw;
                    File.Replace(temp, FilePath, null);
                }
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

sealed class Hud : Window
{
    readonly TextBlock title, source, current, next;
    readonly Border card;
    readonly Border settingsFrame;
    readonly Border headerDragArea;
    readonly StackPanel settings = new StackPanel();
    readonly StackPanel playbackSettings = new StackPanel();
    readonly StackPanel appearanceSettings = new StackPanel { Visibility = Visibility.Collapsed };
    readonly Button playbackTab, appearanceTab;
    readonly Button lockButton, closeButton, settingsButton, previousButton, playButton, nextButton;
    readonly System.Windows.Shapes.Path playIcon;
    readonly StackPanel transport;
    readonly Thumb resizeGrip;
    readonly StackPanel plainNavigation;
    readonly TextBlock settingsNotice;
    readonly Preferences preferences;
    readonly SolidColorBrush highlight = new SolidColorBrush();
    readonly SolidColorBrush titleEdge = new SolidColorBrush();
    readonly DispatcherTimer save = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
    readonly DispatcherTimer poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
    readonly DispatcherTimer render = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly PlaybackTimeline timeline = new PlaybackTimeline();
    Track track;
    Lyrics lyrics;
    Lyrics imported;
    string importedKey;
    string displayedLine;
    bool displayedHighlight;
    LinearGradientBrush[] glyphPaint;
    System.Windows.Media.Color lyricColor;
    string segmentedText;
    int[] textElements;
    string status = "";
    CancellationTokenSource lookup;
    bool reading, closed;
    int misses;
    int plainIndex;
    DateTime retryAt = DateTime.MaxValue;
    DateTime cacheCheckAt = DateTime.MaxValue;
    System.Windows.Forms.NotifyIcon tray;
    System.Windows.Forms.ContextMenuStrip trayMenu;
    System.Drawing.Icon trayIcon;
    System.Windows.Forms.ToolStripMenuItem trayShow, trayLock, traySettings, trayPrevious, trayPlay, trayNext;
    System.Windows.Forms.ToolStripMenuItem trayPlayer;
    int playerRevision;
    bool transportBusy;
    bool? displayedPlaying;
    IntPtr nativeWindow;
    HwndSource nativeSource;
    bool hotkeyRegistered;
    Window unlockSurface;
    HwndSource unlockSource;
    IntPtr unlockHandle;
    Rect unlockBounds = Rect.Empty;
    bool updatingUnlockSurface;
    bool positioning, placementPending, restorePending;
    double preferredHeight;
    const int LockHotkeyId = 0x4844;
    const int ExtendedStyleIndex = -20;
    const int TopmostStyle = 0x08;
    const int MouseTransparentStyle = 0x20;
    const int NoActivateStyle = 0x08000000;
    const uint NoSize = 0x0001, NoMove = 0x0002, NoZOrder = 0x0004, NoActivate = 0x0010;
    static readonly IntPtr HwndTopmost = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct WindowRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out WindowRect bounds);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    static extern int GetWindowStyle(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    static extern int SetWindowStyle(IntPtr window, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnregisterHotKey(IntPtr window, int id);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    static Brush Color(string hex) { return (Brush)new BrushConverter().ConvertFromString(hex); }

    public Hud(Preferences startupPreferences = null)
    {
        preferences = startupPreferences ?? Preferences.Load();
        Title = "Spotifast 歌词浮窗";
        Width = Math.Max(330, Math.Min(1600, preferences.WindowWidth));
        Height = 160;
        Left = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - Width) / 2;
        Top = SystemParameters.WorkArea.Bottom - Height - 26;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        SourceInitialized += (sender, args) => InitializeWindowInput();

        card = new Border
        {
            Background = Color("#ED151B22"), BorderBrush = Color("#FF34404A"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16),
            Padding = new Thickness(19, 10, 13, 10)
        };
        Content = card;
        var layout = new Grid();
        card.Child = layout;
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(29) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });

        var header = new DockPanel { LastChildFill = true };
        headerDragArea = new Border
        {
            Child = header, Background = Brushes.Transparent,
            Margin = new Thickness(-19, -10, -13, 0), Padding = new Thickness(19, 10, 13, 0)
        };
        headerDragArea.MouseLeftButtonDown += (sender, args) =>
        {
            if (!preferences.Locked && args.ButtonState == MouseButtonState.Pressed
                && CanDragHeader(args.OriginalSource as DependencyObject))
            {
                positioning = true;
                try { DragMove(); }
                finally { positioning = false; }
                PlaceWindow(false, true);
                args.Handled = true;
            }
        };
        layout.Children.Add(headerDragArea);
        closeButton = ButtonFor("×", "隐藏到托盘", 30, 21);
        closeButton.Click += (sender, args) => Hide();
        DockPanel.SetDock(closeButton, Dock.Right);
        header.Children.Add(closeButton);
        settingsButton = ButtonFor("⚙", "歌词设置", 30, 18);
        settingsButton.Margin = new Thickness(0, 0, 6, 0);
        settingsButton.Click += (sender, args) => ToggleSettings();
        DockPanel.SetDock(settingsButton, Dock.Right);
        header.Children.Add(settingsButton);
        lockButton = ButtonFor("🔓", "锁定窗口位置和大小", 30, 14);
        lockButton.FontFamily = new FontFamily("Segoe UI Emoji");
        lockButton.Margin = new Thickness(0, 0, 6, 0);
        lockButton.Click += (sender, args) => SetLocked(!preferences.Locked);
        DockPanel.SetDock(lockButton, Dock.Right);
        header.Children.Add(lockButton);

        plainNavigation = new StackPanel
        {
            Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 5, 0)
        };
        var previousLine = ButtonFor("‹", "上一句歌词", 24, 18);
        var followingLine = ButtonFor("›", "下一句歌词", 24, 18);
        previousLine.Click += (sender, args) => MovePlain(-1);
        followingLine.Click += (sender, args) => MovePlain(1);
        plainNavigation.Children.Add(previousLine);
        plainNavigation.Children.Add(followingLine);
        DockPanel.SetDock(plainNavigation, Dock.Right);
        header.Children.Add(plainNavigation);

        source = Text(11, "#FF9EACBA");
        source.Margin = new Thickness(10, 0, 11, 0);
        header.SizeChanged += (sender, args) =>
        {
            // A long provider label must not push the song title out of a narrow HUD.
            source.Visibility = args.NewSize.Width < 440 ? Visibility.Collapsed : Visibility.Visible;
            source.MaxWidth = Math.Max(0, args.NewSize.Width - 365);
        };
        DockPanel.SetDock(source, Dock.Right);
        header.Children.Add(source);
        title = TitleText();
        title.Cursor = Cursors.SizeAll;
        title.ToolTip = "按住拖动浮窗";
        title.Background = Brushes.Transparent;
        header.Children.Add(TitleWithEdge());

        current = Text(27, "#FFF6FAFC");
        current.FontWeight = FontWeights.SemiBold;
        current.TextAlignment = TextAlignment.Center;
        current.TextWrapping = TextWrapping.Wrap;
        current.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        current.ClipToBounds = true;
        current.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 5, ShadowDepth = 1, Opacity = 0.9
        };
        current.Background = Brushes.Transparent;
        current.MouseWheel += (sender, args) => { if (MovePlain(args.Delta > 0 ? -1 : 1)) args.Handled = true; };
        Grid.SetRow(current, 1);
        layout.Children.Add(current);

        next = Text(15, "#FFA6B2BF");
        next.TextAlignment = TextAlignment.Center;
        Grid.SetRow(next, 2);
        layout.Children.Add(next);
        transport = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        previousButton = ButtonFor("⏮", "上一曲", 36, 16);
        playButton = ButtonFor("▶", "播放", 40, 16);
        nextButton = ButtonFor("⏭", "下一曲", 36, 16);
        previousButton.Content = TransportIcon("M5,4 L5,18 M17,4 L8,11 L17,18 Z");
        playIcon = TransportIcon("M7,4 L18,11 L7,18 Z");
        playButton.Content = playIcon;
        nextButton.Content = TransportIcon("M17,4 L17,18 M5,4 L14,11 L5,18 Z");
        System.Windows.Automation.AutomationProperties.SetName(previousButton, "上一曲");
        System.Windows.Automation.AutomationProperties.SetName(nextButton, "下一曲");
        playButton.Margin = new Thickness(6, 0, 6, 0);
        previousButton.Click += async (sender, args) => await SendPlayback("previous");
        playButton.Click += async (sender, args) => await SendPlayback("play-pause");
        nextButton.Click += async (sender, args) => await SendPlayback("next");
        transport.Children.Add(previousButton);
        transport.Children.Add(playButton);
        transport.Children.Add(nextButton);
        Grid.SetRow(transport, 3);
        layout.Children.Add(transport);
        resizeGrip = CreateResizeGrip();
        Grid.SetRowSpan(resizeGrip, 4);
        layout.Children.Add(resizeGrip);

        settings.Margin = new Thickness(14, 12, 14, 12);
        settingsFrame = new Border
        {
            Child = settings, Background = Color("#F418202B"), CornerRadius = new CornerRadius(12),
            BorderBrush = Color("#FF344254"), BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed
        };
        settingsFrame.Resources["AccentBrush"] = Color("#FF9AE5BD");
        using (var theme = typeof(Hud).Assembly.GetManifestResourceStream("HUD.SettingsTheme"))
            settingsFrame.Resources.MergedDictionaries.Add((ResourceDictionary)System.Windows.Markup.XamlReader.Load(theme));
        Grid.SetRow(settingsFrame, 4);
        layout.Children.Add(settingsFrame);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        settings.Children.Add(tabs);
        playbackTab = PanelButton("歌词", "歌词与同步设置", 80);
        appearanceTab = PanelButton("外观", "字体、颜色与边框设置", 80);
        appearanceTab.Margin = new Thickness(6, 0, 0, 0);
        playbackTab.Click += (sender, args) => SelectTab(false);
        appearanceTab.Click += (sender, args) => SelectTab(true);
        tabs.Children.Add(playbackTab);
        tabs.Children.Add(appearanceTab);
        settings.Children.Add(playbackSettings);
        settings.Children.Add(appearanceSettings);

        preferences.FontSize = AddSlider(playbackSettings, "歌词字号", 16, 52, 1, preferences.FontSize, "",
            value => preferences.FontSize = value);
        preferences.TitleFontSize = AddSlider(playbackSettings, "标题字号", 10, 32, 1, preferences.TitleFontSize, "",
            value => preferences.TitleFontSize = value);
        preferences.OffsetMs = AddSlider(playbackSettings, "歌词提前量", -2000, 2000, 50, preferences.OffsetMs, " ms",
            value => preferences.OffsetMs = value);

        var options = new WrapPanel { Margin = new Thickness(0, 10, 0, 12) };
        playbackSettings.Children.Add(options);
        options.Children.Add(AddOption("卡拉 OK 高亮", preferences.Karaoke, value => preferences.Karaoke = value));
        options.Children.Add(AddOption("显示下一句", preferences.Preview, value => preferences.Preview = value));
        options.Children.Add(AddOption("显示简体中文", preferences.SimplifiedLyrics, value => preferences.SimplifiedLyrics = value));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 9) };
        playbackSettings.Children.Add(actions);
        var import = PanelButton("导入当前曲目 LRC", "支持带字词时间戳的增强 LRC", 164);
        import.Click += (sender, args) => ImportLyrics();
        actions.Children.Add(import);
        var reset = PanelButton("清除导入", "恢复自动匹配歌词", 90);
        reset.Margin = new Thickness(6, 0, 0, 0);
        reset.Click += (sender, args) =>
        {
            imported = null;
            importedKey = null;
            settingsNotice.Text = "已恢复自动匹配";
            RenderLyrics();
        };
        actions.Children.Add(reset);
        settingsNotice = Text(11, "#FF8F9FB3");
        settingsNotice.Margin = new Thickness(0, 2, 0, 3);
        settingsNotice.Text = Preferences.LoadError == null
            ? "提前量为正时歌词提前；拖动顶部可移动浮窗。"
            : "配置读写失败，请检查程序目录权限。";
        if (Preferences.LoadError != null) settingsNotice.ToolTip = Preferences.LoadError;
        playbackSettings.Children.Add(settingsNotice);
        BuildAppearance();

        save.Tick += (sender, args) => SavePreferences();
        ApplyPreferences();
        poll.Tick += async (sender, args) => await PollSafely();
        render.Tick += (sender, args) => RenderSafely();
        Loaded += async (sender, args) =>
        {
            SetupTray();
            PlaceWindow(true, false);
            RenderLyrics();
            poll.Start();
            render.Start();
            await PollSafely();
        };
        Closed += (sender, args) =>
        {
            closed = true;
            if (unlockSurface != null) unlockSurface.Close();
            poll.Stop();
            render.Stop();
            if (lookup != null) lookup.Cancel();
            if (save.IsEnabled) SavePreferences();
            if (hotkeyRegistered) UnregisterHotKey(nativeWindow, LockHotkeyId);
            if (nativeSource != null && !nativeSource.IsDisposed) nativeSource.RemoveHook(WindowMessage);
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
                trayMenu.Dispose();
                trayIcon.Dispose();
            }
        };
        IsVisibleChanged += (sender, args) =>
        {
            if (IsVisible && IsLoaded)
            {
                render.Start();
                QueuePlacement(true);
            }
            else render.Stop();
            if (trayShow != null) trayShow.Text = IsVisible ? "隐藏歌词" : "显示歌词";
            SynchronizeUnlockSurface();
        };
        LocationChanged += (sender, args) => SynchronizeUnlockSurface();
        StateChanged += (sender, args) =>
        {
            SynchronizeUnlockSurface();
            QueuePlacement(true);
        };
        Deactivated += (sender, args) => QueuePlacement(false);
        lockButton.LayoutUpdated += (sender, args) =>
        {
            if (preferences.Locked) SynchronizeUnlockSurface();
        };
    }

    sealed class TitleEdgeText : TextBlock
    {
        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() { return null; }
    }

    static TextBlock TitleText(bool edge = false)
    {
        TextBlock text = edge ? new TitleEdgeText() : new TextBlock();
        text.FontWeight = FontWeights.SemiBold;
        text.VerticalAlignment = VerticalAlignment.Center;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.TextWrapping = TextWrapping.NoWrap;
        TextOptions.SetTextFormattingMode(text, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(text, TextRenderingMode.Grayscale);
        TextOptions.SetTextHintingMode(text, TextHintingMode.Fixed);
        return text;
    }

    Grid TitleWithEdge()
    {
        // Keep the foreground on the pixel grid. Only the four non-interactive
        // copies move, so a transparent window needs no blur or opaque label.
        var layer = new Grid();
        foreach (var offset in new[] { new Vector(-1, 0), new Vector(1, 0), new Vector(0, -1), new Vector(0, 1) })
        {
            var edge = TitleText(true);
            edge.IsHitTestVisible = false;
            edge.Foreground = titleEdge;
            edge.RenderTransform = new TranslateTransform(offset.X, offset.Y);
            foreach (var property in new[] { TextBlock.TextProperty, TextBlock.FontFamilyProperty, TextBlock.FontSizeProperty })
                edge.SetBinding(property, new System.Windows.Data.Binding { Source = title, Path = new PropertyPath(property) });
            layer.Children.Add(edge);
        }
        layer.Children.Add(title);
        return layer;
    }

    public static bool CanDragHeader(DependencyObject target)
    {
        while (target != null)
        {
            if (target is ButtonBase) return false;
            var content = target as FrameworkContentElement;
            target = content != null ? content.Parent : VisualTreeHelper.GetParent(target);
        }
        return true;
    }

    Button PanelButton(string label, string tip, double width)
    {
        return new Button
        {
            Content = label, ToolTip = tip, Width = width,
            Style = (Style)settingsFrame.Resources["HudPanelButton"]
        };
    }

    static Button ButtonFor(string label, string tip, double width, double size)
    {
        var surface = new FrameworkElementFactory(typeof(Border));
        surface.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        surface.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = surface };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(OpacityProperty, 1.0));
        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(OpacityProperty, 0.55));
        var disabled = new Trigger { Property = IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(OpacityProperty, 0.3));
        template.Triggers.Add(hover);
        template.Triggers.Add(pressed);
        template.Triggers.Add(disabled);
        return new Button
        {
            Content = label, FontSize = size, Width = width, Height = 27, Padding = new Thickness(0),
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, Opacity = 0.85,
            Foreground = Color("#FFE0E8F0"), Cursor = Cursors.Hand, ToolTip = tip,
            Template = template,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 3, ShadowDepth = 1, Opacity = 0.65
            }
        };
    }

    static System.Windows.Shapes.Path TransportIcon(string geometry)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry), Width = 18, Height = 18,
            Stretch = Stretch.Uniform, StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        var foreground = new System.Windows.Data.Binding("Foreground")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(
                System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
        };
        icon.SetBinding(System.Windows.Shapes.Path.FillProperty, foreground);
        icon.SetBinding(System.Windows.Shapes.Path.StrokeProperty, foreground);
        return icon;
    }

    void SetupTray()
    {
        if (tray != null) return;
        using (var stream = typeof(Hud).Assembly.GetManifestResourceStream("HUD.Icon"))
        using (var icon = new System.Drawing.Icon(stream))
            trayIcon = (System.Drawing.Icon)icon.Clone();
        trayMenu = new System.Windows.Forms.ContextMenuStrip();
        trayShow = new System.Windows.Forms.ToolStripMenuItem("隐藏歌词");
        trayShow.Click += (sender, args) => { if (IsVisible) Hide(); else ShowFromTray(); };
        trayLock = new System.Windows.Forms.ToolStripMenuItem("锁定并穿透鼠标") { Checked = preferences.Locked };
        if (hotkeyRegistered) trayLock.ShortcutKeyDisplayString = "Ctrl+Alt+L";
        trayLock.Click += (sender, args) => SetLocked(!preferences.Locked);
        var resetPosition = new System.Windows.Forms.ToolStripMenuItem("重置位置");
        resetPosition.Click += (sender, args) => ResetPosition();
        trayPlayer = new System.Windows.Forms.ToolStripMenuItem("播放器");
        AddPlayerOption("自动跟随", null);
        AddPlayerOption("Sonora", PlayerKind.Sonora);
        AddPlayerOption("Spotifast", PlayerKind.Spotifast);
        UpdatePlayerMenu();
        trayPrevious = new System.Windows.Forms.ToolStripMenuItem("上一曲");
        trayPlay = new System.Windows.Forms.ToolStripMenuItem("播放");
        trayNext = new System.Windows.Forms.ToolStripMenuItem("下一曲");
        trayPrevious.Click += async (sender, args) => await SendPlayback("previous");
        trayPlay.Click += async (sender, args) => await SendPlayback("play-pause");
        trayNext.Click += async (sender, args) => await SendPlayback("next");
        traySettings = new System.Windows.Forms.ToolStripMenuItem("设置") { Enabled = !preferences.Locked };
        traySettings.Click += (sender, args) =>
        {
            ShowFromTray();
            if (settingsFrame.Visibility != Visibility.Visible) ToggleSettings();
        };
        var licenses = new System.Windows.Forms.ToolStripMenuItem("开源许可");
        licenses.Click += (sender, args) => ShowLicenses();
        var exit = new System.Windows.Forms.ToolStripMenuItem("退出");
        exit.Click += (sender, args) => Close();
        trayMenu.Items.AddRange(new System.Windows.Forms.ToolStripItem[]
        {
            trayShow, trayLock, traySettings, resetPosition, new System.Windows.Forms.ToolStripSeparator(),
            trayPlayer, trayPrevious, trayPlay, trayNext, new System.Windows.Forms.ToolStripSeparator(), licenses, exit
        });
        tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = trayIcon, Text = "Spotifast Lyrics HUD v" + typeof(Hud).Assembly.GetName().Version.ToString(3),
            ContextMenuStrip = trayMenu, Visible = true
        };
        tray.DoubleClick += (sender, args) => ShowFromTray();
        UpdateTransport();
    }

    void AddPlayerOption(string name, PlayerKind? value)
    {
        var item = new System.Windows.Forms.ToolStripMenuItem(name) { Tag = value };
        item.Click += async (sender, args) =>
        {
            if (preferences.PreferredPlayer == value) return;
            preferences.PreferredPlayer = value;
            playerRevision++;
            if (lookup != null) lookup.Cancel();
            track = null;
            lyrics = null;
            misses = 0;
            UpdatePlayerMenu();
            RenderSafely();
            ScheduleSave();
            await PollSafely();
        };
        trayPlayer.DropDownItems.Add(item);
    }

    void UpdatePlayerMenu()
    {
        if (trayPlayer == null) return;
        foreach (System.Windows.Forms.ToolStripMenuItem option in trayPlayer.DropDownItems)
            option.Checked = Equals(option.Tag, preferences.PreferredPlayer);
        trayPlayer.Text = "播放器 · " + (track != null ? track.Player.ToString()
            : preferences.PreferredPlayer.HasValue ? preferences.PreferredPlayer.ToString() : "自动跟随");
    }

    internal static string LicenseText(string resource)
    {
        using (var stream = typeof(Hud).Assembly.GetManifestResourceStream(resource))
        {
            if (stream == null) throw new InvalidOperationException("Missing license: " + resource);
            using (var reader = new System.IO.StreamReader(stream)) return reader.ReadToEnd();
        }
    }

    internal static Window CreateLicenseWindow()
    {
        var tabs = new TabControl { Margin = new Thickness(12) };
        foreach (var entry in new[] {
            new[] { "Spotifast Lyrics HUD · MIT", "HUD.LICENSE" },
            new[] { "OpenCC 1.2.0 · Apache-2.0", "OpenCC.LICENSE" } })
        {
            tabs.Items.Add(new TabItem { Header = entry[0], Content = new TextBox {
                Text = LicenseText(entry[1]), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12),
                FontFamily = new FontFamily("Segoe UI"), FontSize = 14 } });
        }
        return new Window { Title = "开源许可 / Open-source licenses", Width = 760, Height = 560,
            MinWidth = 420, MinHeight = 280, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = tabs };
    }

    void ShowLicenses()
    {
        CreateLicenseWindow().ShowDialog();
    }

    public void ShowFromTray()
    {
        if (closed) return;
        Show();
        WindowState = WindowState.Normal;
        QueuePlacement(true);
        if (!preferences.Locked) Activate();
    }

    void SetLocked(bool locked)
    {
        bool previous = preferences.Locked;
        preferences.Locked = locked;
        try { ApplyWindowInput(); }
        catch (System.ComponentModel.Win32Exception error)
        {
            preferences.Locked = previous;
            settingsNotice.Text = "无法切换鼠标穿透。";
            if (tray != null)
                tray.ShowBalloonTip(3500, "鼠标穿透", error.Message, System.Windows.Forms.ToolTipIcon.Warning);
            return;
        }
        if (locked) settingsFrame.Visibility = Visibility.Collapsed;
        PreferencesChanged();
        QueuePlacement(true);
    }

    void SynchronizeUnlockSurface()
    {
        if (updatingUnlockSurface) return;
        updatingUnlockSurface = true;
        try
        {
            if (closed || !preferences.Locked || !IsVisible || !IsLoaded || WindowState == WindowState.Minimized)
            {
                if (unlockSurface != null && unlockSurface.IsVisible) unlockSurface.Hide();
                return;
            }
            if (!lockButton.IsArrangeValid || lockButton.ActualWidth <= 0) return;
            var first = lockButton.PointToScreen(new Point(0, 0));
            var last = lockButton.PointToScreen(new Point(lockButton.ActualWidth, lockButton.ActualHeight));
            var bounds = new Rect(Math.Floor(first.X), Math.Floor(first.Y),
                Math.Ceiling(last.X) - Math.Floor(first.X), Math.Ceiling(last.Y) - Math.Floor(first.Y));
            if (unlockSurface == null)
            {
                // Keep all visible pixels on the HUD. The owned window only receives clicks.
                var button = ButtonFor("", "解锁窗口", 30, 14);
                button.Effect = null;
                button.Focusable = false;
                button.FocusVisualStyle = null;
                button.Click += (sender, args) => SetLocked(false);
                System.Windows.Automation.AutomationProperties.SetName(button, "解锁窗口");
                unlockSurface = new Window
                {
                    Title = "Spotifast 解锁按钮", Owner = this, Content = button,
                    Width = lockButton.ActualWidth, Height = lockButton.ActualHeight,
                    Left = Left, Top = Top, WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
                    Background = Color("#01000000"), ShowInTaskbar = false,
                    ShowActivated = false, Focusable = false
                };
                unlockSurface.SourceInitialized += (sender, args) =>
                {
                    unlockHandle = new WindowInteropHelper(unlockSurface).Handle;
                    SetWindowStyle(unlockHandle, ExtendedStyleIndex,
                        GetWindowStyle(unlockHandle, ExtendedStyleIndex) | NoActivateStyle);
                    unlockSource = HwndSource.FromHwnd(unlockHandle);
                    unlockSource.AddHook(UnlockWindowMessage);
                };
                unlockSurface.Closed += (sender, args) =>
                {
                    if (unlockSource != null && !unlockSource.IsDisposed)
                        unlockSource.RemoveHook(UnlockWindowMessage);
                    unlockSource = null;
                    unlockHandle = IntPtr.Zero;
                    unlockSurface = null;
                    unlockBounds = Rect.Empty;
                };
                new WindowInteropHelper(unlockSurface).EnsureHandle();
            }
            bool showing = !unlockSurface.IsVisible;
            if (showing || unlockBounds != bounds)
            {
                if (showing) unlockSurface.Show();
                if (SetWindowPos(unlockHandle, IntPtr.Zero, (int)bounds.X, (int)bounds.Y,
                    (int)bounds.Width, (int)bounds.Height, NoActivate | NoZOrder))
                    unlockBounds = bounds;
            }
        }
        finally { updatingUnlockSurface = false; }
    }

    IntPtr UnlockWindowMessage(IntPtr window, int message, IntPtr parameter, IntPtr data, ref bool handled)
    {
        if (message == 0x0021)
        {
            handled = true;
            return new IntPtr(3);
        }
        return IntPtr.Zero;
    }

    void InitializeWindowInput()
    {
        nativeWindow = new WindowInteropHelper(this).Handle;
        nativeSource = HwndSource.FromHwnd(nativeWindow);
        nativeSource.AddHook(WindowMessage);
        hotkeyRegistered = RegisterHotKey(nativeWindow, LockHotkeyId, 0x4003, 0x4C);
        try { ApplyWindowInput(); }
        catch (System.ComponentModel.Win32Exception)
        {
            preferences.Locked = false;
            ApplyPreferences();
            settingsNotice.Text = "无法启用鼠标穿透，窗口已解锁。";
        }
        if (!hotkeyRegistered) settingsNotice.Text = "Ctrl+Alt+L 已被占用，请从托盘切换锁定。";
    }

    void ApplyWindowInput()
    {
        if (nativeWindow == IntPtr.Zero) return;
        int style = GetWindowStyle(nativeWindow, ExtendedStyleIndex);
        int flags = MouseTransparentStyle | NoActivateStyle;
        int desired = preferences.Locked ? style | flags : style & ~flags;
        if (style == desired) return;
        if (SetWindowStyle(nativeWindow, ExtendedStyleIndex, desired) == 0)
        {
            int error = Marshal.GetLastWin32Error();
            if (error != 0) throw new System.ComponentModel.Win32Exception(error);
        }
    }

    IntPtr WindowMessage(IntPtr window, int message, IntPtr parameter, IntPtr data, ref bool handled)
    {
        // WM_DISPLAYCHANGE, WM_DPICHANGED and WM_SETTINGCHANGE / SPI_SETWORKAREA.
        if (message == 0x007E || message == 0x02E0 || (message == 0x001A && parameter.ToInt64() == 0x002F))
            QueuePlacement(true);
        if (message == 0x0312 && parameter.ToInt32() == LockHotkeyId)
        {
            SetLocked(!preferences.Locked);
            handled = true;
        }
        if (message == 0x0021 && preferences.Locked)
        {
            handled = true;
            return new IntPtr(3);
        }
        return IntPtr.Zero;
    }

    async Task SendPlayback(string command)
    {
        if (transportBusy || closed || track == null) return;
        var player = track.Player;
        transportBusy = true;
        UpdateTransport();
        try
        {
            await Task.Run(() => PlayerHub.Send(player, command));
            if (!closed) await RefreshTrack();
        }
        catch (Exception error)
        {
            if (!Diagnostics.Recoverable(error)) throw;
            if (!closed && tray != null)
                tray.ShowBalloonTip(3500, player + " 播放控制", error.Message, System.Windows.Forms.ToolTipIcon.Warning);
        }
        finally
        {
            transportBusy = false;
            if (!closed) UpdateTransport();
        }
    }

    void UpdateTransport()
    {
        bool enabled = track != null && !transportBusy;
        bool playing = track != null && track.Playing;
        if (displayedPlaying != playing)
        {
            playIcon.Data = Geometry.Parse(playing
                ? "M6,4 L9,4 L9,18 L6,18 Z M13,4 L16,4 L16,18 L13,18 Z"
                : "M7,4 L18,11 L7,18 Z");
            displayedPlaying = playing;
        }
        playButton.ToolTip = playing ? "暂停" : "播放";
        System.Windows.Automation.AutomationProperties.SetName(playButton, playing ? "暂停" : "播放");
        previousButton.IsEnabled = enabled;
        playButton.IsEnabled = enabled;
        nextButton.IsEnabled = enabled;
        if (trayPlay != null)
        {
            trayPlay.Text = playing ? "暂停" : "播放";
            trayPlay.Enabled = enabled;
            trayPrevious.Enabled = enabled;
            trayNext.Enabled = enabled;
        }
    }

    bool CanPlaceWindow
    {
        get { return !closed && !positioning && IsLoaded && IsVisible && WindowState == WindowState.Normal; }
    }

    void RaiseWindow()
    {
        // Raising the owner also raises its owned input surface. Never activate or unhide either.
        SetWindowPos(nativeWindow, HwndTopmost, 0, 0, 0, 0, NoMove | NoSize | NoActivate);
    }

    void QueuePlacement(bool restore)
    {
        if (!CanPlaceWindow) return;
        restorePending |= restore;
        if (placementPending) return;
        placementPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            bool useSavedPosition = restorePending;
            restorePending = placementPending = false;
            PlaceWindow(useSavedPosition, false);
        }));
    }

    void ResetPosition()
    {
        preferences.WindowLeft = preferences.WindowBottom = null;
        ScheduleSave();
        ShowFromTray();
    }

    // Screen.WorkingArea and GetWindowRect use device pixels. Keep the anchor in that
    // coordinate system even for a secondary monitor to the left of the primary.
    internal static PixelRect FitToWorkArea(PixelRect bounds, PixelRect work)
    {
        int width = Math.Min(bounds.Width, work.Width);
        int height = Math.Min(bounds.Height, work.Height);
        int x = Math.Max(work.Left, Math.Min(work.Right - width, bounds.Left));
        int y = Math.Max(work.Top, Math.Min(work.Bottom - height, bounds.Top));
        return new PixelRect(x, y, width, height);
    }

    void PlaceWindow(bool restore, bool remember)
    {
        WindowRect actual;
        if (!CanPlaceWindow || !GetWindowRect(nativeWindow, out actual)) return;
        var scale = nativeSource.CompositionTarget.TransformToDevice;
        var desired = PixelRect.FromLTRB(actual.Left, actual.Top, actual.Right, actual.Bottom);
        if (restore)
        {
            desired.Width = (int)Math.Ceiling(Math.Max(330, Math.Min(1600, preferences.WindowWidth)) * scale.M11);
            desired.Height = (int)Math.Ceiling(preferredHeight * scale.M22);
            var primary = Screen.PrimaryScreen.WorkingArea;
            desired.X = preferences.WindowLeft ?? primary.Left + (primary.Width - desired.Width) / 2;
            desired.Y = (preferences.WindowBottom ?? primary.Bottom - (int)Math.Round(26 * scale.M22)) - desired.Height;
        }
        // An expanded settings panel may overlap an adjacent display. Its bottom-left
        // anchor still belongs to the display chosen when the user released the mouse.
        var monitor = restore
            ? Screen.FromPoint(new System.Drawing.Point(desired.Left, desired.Bottom - 1))
            : Screen.FromRectangle(desired);
        var work = monitor.WorkingArea;
        var fitted = FitToWorkArea(desired, work);
        if (fitted.Width <= 0 || fitted.Height <= 0) return;
        positioning = true;
        try
        {
            if (actual.Right - actual.Left != fitted.Width) Width = fitted.Width / scale.M11;
            if (actual.Bottom - actual.Top != fitted.Height) Height = fitted.Height / scale.M22;
            if (actual.Left != fitted.Left || actual.Top != fitted.Top)
                SetWindowPos(nativeWindow, IntPtr.Zero, fitted.Left, fitted.Top, 0, 0,
                    NoSize | NoActivate | NoZOrder);
            if (remember)
            {
                preferences.WindowLeft = fitted.Left;
                preferences.WindowBottom = fitted.Bottom;
                ScheduleSave();
            }
            RaiseWindow();
        }
        finally { positioning = false; }
        SynchronizeUnlockSurface();
    }

    double MinimumHudHeight()
    {
        return Math.Max(29, preferences.TitleFontSize + 10)
            + current.LineHeight * 2 + (preferences.Preview ? next.FontSize + 13 : 0)
            + 22 + (preferences.Locked ? 0 : 34) + preferences.BorderWidth * 2;
    }

    Thumb CreateResizeGrip()
    {
        var grip = new Thumb
        {
            Width = 22, Height = 22, Cursor = Cursors.SizeNWSE, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -8, -5),
            ToolTip = "拖动调整浮窗宽高", Foreground = highlight
        };
        System.Windows.Automation.AutomationProperties.SetName(grip, "调整浮窗大小");
        var hitArea = new FrameworkElementFactory(typeof(Border));
        hitArea.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        hitArea.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        var mark = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        mark.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 5,17 L 17,5 M 10,17 L 17,10 M 15,17 L 17,15"));
        mark.SetBinding(System.Windows.Shapes.Path.StrokeProperty, new System.Windows.Data.Binding("Foreground")
        {
            RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent
        });
        mark.SetValue(System.Windows.Shapes.Path.StrokeThicknessProperty, 1.4);
        hitArea.AppendChild(mark);
        grip.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = hitArea };

        Point start = new Point();
        Size original = new Size();
        Size available = new Size();
        Matrix fromPixels = Matrix.Identity;
        grip.DragStarted += (sender, args) =>
        {
            if (preferences.Locked) return;
            fromPixels = PresentationSource.FromVisual(this).CompositionTarget.TransformFromDevice;
            var work = Screen.FromHandle(nativeWindow).WorkingArea;
            available = new Size(work.Width * fromPixels.M11, work.Height * fromPixels.M22);
            start = fromPixels.Transform(PointToScreen(Mouse.GetPosition(this)));
            original = new Size(Width, Height);
        };
        grip.DragDelta += (sender, args) =>
        {
            if (preferences.Locked) return;
            var delta = fromPixels.Transform(PointToScreen(Mouse.GetPosition(this))) - start;
            Width = Math.Min(available.Width, Math.Max(330, Math.Min(1600, original.Width + delta.X)));
            Height = Math.Min(available.Height, Math.Max(MinimumHudHeight(), original.Height + delta.Y));
        };
        grip.DragCompleted += (sender, args) =>
        {
            if (preferences.Locked) return;
            if (args.Canceled)
            {
                Width = original.Width;
                Height = original.Height;
                return;
            }
            if (Math.Abs(Width - original.Width) < 1 && Math.Abs(Height - original.Height) < 1) return;
            preferences.WindowWidth = (int)Math.Round(Width);
            preferences.WindowHeight = (int)Math.Round(Height);
            preferredHeight = Height;
            PlaceWindow(false, true);
        };
        return grip;
    }

    void AddFontPicker(string label, List<string> names, string selected, Action<string> set)
    {
        var fontRow = new DockPanel { Height = 38 };
        appearanceSettings.Children.Add(fontRow);
        var fontLabel = Text(13, "#FFD1DCE9");
        fontLabel.Text = label;
        fontLabel.Width = 112;
        fontRow.Children.Add(fontLabel);
        var fonts = new ComboBox
        {
            ItemsSource = names, SelectedItem = selected,
            MaxDropDownHeight = 240, Height = 32, IsTextSearchEnabled = true,
            Style = (Style)settingsFrame.Resources["HudComboBox"],
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        System.Windows.Automation.AutomationProperties.SetName(fonts, label);
        fonts.SelectionChanged += (sender, args) =>
        {
            if (fonts.SelectedItem == null) return;
            set((string)fonts.SelectedItem);
            PreferencesChanged();
        };
        fontRow.Children.Add(fonts);
    }

    void BuildAppearance()
    {
        var names = Fonts.SystemFontFamilies.Select(f => f.Source).Distinct()
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (!names.Contains(preferences.FontName)) preferences.FontName = "Microsoft YaHei UI";
        if (!names.Contains(preferences.FontName)) names.Insert(0, preferences.FontName);
        if (!names.Contains(preferences.TitleFontName)) preferences.TitleFontName = null;
        AddFontPicker("歌词字体", names, preferences.FontName, name => preferences.FontName = name);
        const string follow = "跟随歌词字体";
        var titleFonts = new List<string>(names);
        titleFonts.Insert(0, follow);
        AddFontPicker("标题字体", titleFonts, preferences.TitleFontName ?? follow,
            name => preferences.TitleFontName = name == follow ? null : name);

        var colors = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Margin = new Thickness(-3, 7, -3, 8) };
        appearanceSettings.Children.Add(colors);
        preferences.BackgroundColor = AddColor(colors, "背景色", preferences.BackgroundColor, "#151B22", value => preferences.BackgroundColor = value);
        preferences.TextColor = AddColor(colors, "歌词色", preferences.TextColor, "#F6FAFC", value => preferences.TextColor = value);
        preferences.HighlightColor = AddColor(colors, "高亮色", preferences.HighlightColor, "#9AE5BD", value => preferences.HighlightColor = value);
        preferences.BorderColor = AddColor(colors, "边框色", preferences.BorderColor, "#34404A", value => preferences.BorderColor = value);

        preferences.Background = AddSlider(appearanceSettings, "背景不透明度", 0, 100, 1, preferences.Background, "%",
            value => preferences.Background = value);
        preferences.BorderWidth = AddSlider(appearanceSettings, "边框粗细", 0, 8, 1, preferences.BorderWidth, " px",
            value => preferences.BorderWidth = value);
        preferences.CornerRadius = AddSlider(appearanceSettings, "边框圆角", 0, 36, 1, preferences.CornerRadius, " px",
            value => preferences.CornerRadius = value);
    }

    string AddColor(Panel parent, string label, string initial, string fallback, Action<string> set)
    {
        var value = initial != null && Regex.IsMatch(initial, @"^#[0-9a-fA-F]{6}$") ? initial : fallback;
        var button = PanelButton(label, "点击选择" + label, double.NaN);
        button.Margin = new Thickness(3, 3, 3, 3);
        button.Height = 34;
        var contents = new StackPanel { Orientation = Orientation.Horizontal };
        var swatch = new Border
        {
            Background = Color(value), Width = 15, Height = 15,
            BorderThickness = new Thickness(1), BorderBrush = Color("#FFA6B2BF"),
            CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 8, 0)
        };
        var caption = new TextBlock { Text = label + "  " + value };
        contents.Children.Add(swatch);
        contents.Children.Add(caption);
        button.Content = contents;
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        button.Click += (sender, args) =>
        {
            using (var picker = new System.Windows.Forms.ColorDialog
            {
                FullOpen = true, AnyColor = true, SolidColorOnly = true,
                Color = System.Drawing.ColorTranslator.FromHtml(value)
            })
            {
                var owner = new DialogOwner(new System.Windows.Interop.WindowInteropHelper(this).Handle);
                if (picker.ShowDialog(owner) != System.Windows.Forms.DialogResult.OK) return;
                var chosen = picker.Color;
                value = string.Format("#{0:X2}{1:X2}{2:X2}", chosen.R, chosen.G, chosen.B);
            }
            swatch.Background = Color(value);
            caption.Text = label + "  " + value;
            set(value);
            PreferencesChanged();
        };
        parent.Children.Add(button);
        return value;
    }

    sealed class DialogOwner : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle { get; private set; }
        public DialogOwner(IntPtr handle) { Handle = handle; }
    }

    int AddSlider(Panel parent, string label, int min, int max, int step, int initial, string unit, Action<int> set)
    {
        int value = Math.Max(min, Math.Min(max, initial));
        var row = new DockPanel { Height = 34 };
        parent.Children.Add(row);
        var name = Text(13, "#FFD1DCE9");
        name.Width = 112;
        name.Text = label;
        row.Children.Add(name);
        var readout = Text(12, "#FFD1DCE9");
        readout.Foreground = highlight;
        readout.Width = 70;
        readout.TextAlignment = TextAlignment.Right;
        readout.Text = value + unit;
        DockPanel.SetDock(readout, Dock.Right);
        row.Children.Add(readout);
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = value, TickFrequency = step, SmallChange = step,
            LargeChange = step * 5, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)settingsFrame.Resources["HudSlider"]
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, label);
        slider.ValueChanged += (sender, args) =>
        {
            int updated = (int)args.NewValue;
            readout.Text = updated + unit;
            set(updated);
            PreferencesChanged();
        };
        row.Children.Add(slider);
        return value;
    }

    CheckBox AddOption(string label, bool value, Action<bool> set)
    {
        var check = new CheckBox
        {
            Content = label, IsChecked = value, Style = (Style)settingsFrame.Resources["HudCheckBox"],
            Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center
        };
        RoutedEventHandler changed = (sender, args) =>
        {
            set(check.IsChecked == true);
            PreferencesChanged();
        };
        check.Checked += changed;
        check.Unchecked += changed;
        return check;
    }

    void PreferencesChanged()
    {
        ApplyPreferences();
        RenderLyrics();
        ScheduleSave();
    }

    void ScheduleSave()
    {
        save.Stop();
        save.Start();
    }

    void SavePreferences()
    {
        save.Stop();
        try { preferences.Save(); }
        catch (IOException) { settingsNotice.Text = "设置暂时无法保存"; }
        catch (UnauthorizedAccessException) { settingsNotice.Text = "设置暂时无法保存"; }
    }

    void ApplyPreferences()
    {
        var background = ((SolidColorBrush)Color(preferences.BackgroundColor)).Color;
        card.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(
            (byte)Math.Round(preferences.Background * 255 / 100.0), background.R, background.G, background.B));
        card.BorderBrush = Color(preferences.BorderColor);
        card.BorderThickness = new Thickness(preferences.BorderWidth);
        card.CornerRadius = new CornerRadius(preferences.CornerRadius);
        var textBrush = (SolidColorBrush)Color(preferences.TextColor);
        var accent = ((SolidColorBrush)Color(preferences.HighlightColor)).Color;
        current.Foreground = textBrush;
        next.Foreground = new SolidColorBrush(textBrush.Color) { Opacity = 0.72 };
        highlight.Color = accent;
        settingsFrame.Resources["AccentBrush"] = new SolidColorBrush(accent);
        title.Foreground = highlight;
        // Select the edge against the accent itself, since the desktop behind us can change.
        double brightness = (accent.R * 0.299 + accent.G * 0.587 + accent.B * 0.114) / 255;
        titleEdge.Color = brightness >= 0.46
            ? System.Windows.Media.Color.FromArgb(155, 10, 13, 23)
            : System.Windows.Media.Color.FromArgb(170, 250, 251, 255);
        lyricColor = textBrush.Color;
        if (glyphPaint != null)
        {
            foreach (var brush in glyphPaint)
            {
                brush.GradientStops[0].Color = accent;
                brush.GradientStops[1].Color = lyricColor;
            }
        }
        var font = new FontFamily(preferences.FontName + ", Microsoft YaHei UI, Segoe UI");
        current.FontFamily = font;
        next.FontFamily = font;
        title.FontFamily = preferences.TitleFontName == null ? font
            : new FontFamily(preferences.TitleFontName + ", Microsoft YaHei UI, Segoe UI");
        title.FontSize = preferences.TitleFontSize;
        current.FontSize = preferences.FontSize;
        current.LineHeight = Math.Ceiling(preferences.FontSize * 1.18);
        current.MaxHeight = current.LineHeight * 2;
        next.FontSize = Math.Max(11, Math.Round(preferences.FontSize * 0.56));
        next.Visibility = preferences.Preview ? Visibility.Visible : Visibility.Collapsed;
        var layout = (Grid)card.Child;
        bool settingsOpen = settingsFrame.Visibility == Visibility.Visible;
        var controlsVisibility = preferences.Locked ? Visibility.Collapsed : Visibility.Visible;
        closeButton.Visibility = controlsVisibility;
        settingsButton.Visibility = controlsVisibility;
        transport.Visibility = controlsVisibility;
        if (preferences.Locked) plainNavigation.Visibility = Visibility.Collapsed;
        layout.RowDefinitions[3].Height = new GridLength(preferences.Locked ? 0 : 34);
        resizeGrip.Visibility = settingsOpen || preferences.Locked ? Visibility.Collapsed : Visibility.Visible;
        resizeGrip.IsEnabled = !preferences.Locked;
        title.Cursor = preferences.Locked ? Cursors.Arrow : Cursors.SizeAll;
        headerDragArea.Cursor = preferences.Locked ? Cursors.Arrow : Cursors.SizeAll;
        lockButton.Content = preferences.Locked ? "🔒" : "🔓";
        lockButton.ToolTip = preferences.Locked
            ? "点击解锁窗口，也可用 Ctrl+Alt+L 或托盘"
            : "锁定并穿透鼠标（Ctrl+Alt+L）";
        if (trayLock != null) trayLock.Checked = preferences.Locked;
        if (traySettings != null) traySettings.Enabled = !preferences.Locked;
        bool appearanceSelected = appearanceSettings.Visibility == Visibility.Visible;
        var tabAccent = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, accent.R, accent.G, accent.B));
        playbackTab.Background = appearanceSelected ? Brushes.Transparent : tabAccent;
        appearanceTab.Background = appearanceSelected ? tabAccent : Brushes.Transparent;
        playbackTab.Foreground = appearanceSelected ? Color("#FF9AABC0") : highlight;
        appearanceTab.Foreground = appearanceSelected ? highlight : Color("#FF9AABC0");
        var tabBorder = new SolidColorBrush(System.Windows.Media.Color.FromArgb(85, accent.R, accent.G, accent.B));
        playbackTab.BorderBrush = appearanceSelected ? Brushes.Transparent : tabBorder;
        appearanceTab.BorderBrush = appearanceSelected ? tabBorder : Brushes.Transparent;
        double headerHeight = settingsOpen ? 42 : Math.Max(29, preferences.TitleFontSize + 10);
        double previewHeight = preferences.Preview ? (settingsOpen ? 42 : next.FontSize + 13) : 0;
        layout.RowDefinitions[0].Height = new GridLength(headerHeight);
        layout.RowDefinitions[2].Height = new GridLength(previewHeight);
        double lyricHeight = settingsOpen ? Math.Ceiling(52 * 1.18) * 2 : current.MaxHeight;
        if (settingsOpen && appearanceSelected) lyricHeight = Math.Max(current.MaxHeight, lyricHeight - 38);
        double newHeight = headerHeight + lyricHeight + previewHeight + 37
            + (preferences.Locked ? 0 : 34) + preferences.BorderWidth * 2;
        if (!settingsOpen && preferences.WindowHeight > 0)
            newHeight = Math.Max(MinimumHudHeight(), Math.Min(16384, preferences.WindowHeight));
        double settingsHeight = 0;
        if (settingsOpen)
        {
            var page = appearanceSettings.Visibility == Visibility.Visible ? appearanceSettings : playbackSettings;
            page.Measure(new Size(Math.Max(0, Width - 62 - preferences.BorderWidth * 2), double.PositiveInfinity));
            settingsHeight = page.DesiredSize.Height + 68;
            settings.InvalidateMeasure();
            settingsFrame.InvalidateMeasure();
        }
        layout.RowDefinitions[4].Height = new GridLength(settingsHeight);
        if (settingsHeight > 0) newHeight += settingsHeight + 7;
        if (preferredHeight != newHeight)
        {
            preferredHeight = newHeight;
            if (!IsLoaded)
            {
                Top += Height - newHeight;
                Height = newHeight;
            }
            else QueuePlacement(true);
        }
        SynchronizeUnlockSurface();
    }

    void ToggleSettings()
    {
        if (preferences.Locked) return;
        settingsFrame.Visibility = settingsFrame.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        ApplyPreferences();
    }

    void SelectTab(bool appearance)
    {
        playbackSettings.Visibility = appearance ? Visibility.Collapsed : Visibility.Visible;
        appearanceSettings.Visibility = appearance ? Visibility.Visible : Visibility.Collapsed;
        ApplyPreferences();
    }

    void ImportLyrics()
    {
        if (track == null) { settingsNotice.Text = "请先在 Sonora 或 Spotifast 播放一首歌"; return; }
        var key = track.Key;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "为当前曲目选择歌词", Filter = "LRC 歌词 (*.lrc)|*.lrc", CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        if (track == null || track.Key != key) { settingsNotice.Text = "曲目已切换，请重新选择"; return; }
        try
        {
            if (new FileInfo(dialog.FileName).Length > 1024 * 1024)
            {
                settingsNotice.Text = "歌词文件超过 1 MB";
                return;
            }
            var result = Lookup.ParseLrc(File.ReadAllText(dialog.FileName, Encoding.UTF8), "导入 LRC");
            if (result == null) { settingsNotice.Text = "文件中没有可读的时间戳"; return; }
            imported = result;
            importedKey = key;
            settingsNotice.Text = result.lines.Any(line => line.Segments != null)
                ? "已导入字词时间戳" : "已导入逐行时间戳";
            RenderLyrics();
        }
        catch (IOException) { settingsNotice.Text = "无法读取歌词文件"; }
        catch (UnauthorizedAccessException) { settingsNotice.Text = "无法读取歌词文件"; }
    }

    static TextBlock Text(double size, string color)
    {
        return new TextBlock
        {
            FontSize = size, Foreground = Color(color),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
    }

    async Task RefreshTrack()
    {
        if (reading || closed) return;
        reading = true;
        Track latest = null;
        int revision = playerRevision;
        var preferred = preferences.PreferredPlayer;
        PlayerKind? previous = track == null ? (PlayerKind?)null : track.Player;
        try { latest = await Task.Run(() => PlayerHub.Read(preferred, previous)); }
        catch (System.ComponentModel.Win32Exception) { }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        catch (AggregateException) { }
        finally { reading = false; }
        if (closed || revision != playerRevision) return;
        if (latest == null && track != null && ++misses < 2) return;
        if (latest != null) misses = 0;
        var interval = TimeSpan.FromMilliseconds(latest != null && latest.Player == PlayerKind.Sonora && latest.Playing ? 200 : 600);
        if (poll.Interval != interval) poll.Interval = interval;
        bool changed = (latest == null ? null : latest.Key) != (track == null ? null : track.Key);
        track = latest;
        timeline.Update(latest, clock.Elapsed.TotalMilliseconds, changed);
        if (changed)
        {
            playerRevision++;
            UpdatePlayerMenu();
            if (lookup != null) lookup.Cancel();
            lyrics = null;
            plainIndex = 0;
            status = "";
            retryAt = DateTime.MaxValue;
            cacheCheckAt = DateTime.MaxValue;
        }
        if (latest != null && latest.Player == PlayerKind.Sonora)
        {
            if (changed || DateTime.UtcNow >= cacheCheckAt || DateTime.UtcNow >= retryAt)
                await RefreshSonora(latest, changed);
        }
        else if (latest != null && (changed || DateTime.UtcNow >= retryAt))
            await RefreshLyrics(latest);
        else if (latest != null && DateTime.UtcNow >= cacheCheckAt)
            await RefreshCachedTiming(latest);
        RenderLyrics();
    }

    async Task PollSafely()
    {
        try
        {
            if (CanPlaceWindow && (GetWindowStyle(nativeWindow, ExtendedStyleIndex) & TopmostStyle) == 0)
                RaiseWindow();
            await RefreshTrack();
        }
        catch (Exception error)
        {
            if (!Diagnostics.Recoverable(error)) throw;
            Diagnostics.Log("playback-refresh", error);
            retryAt = DateTime.UtcNow.AddSeconds(3);
            cacheCheckAt = DateTime.UtcNow.AddSeconds(3);
        }
    }

    void RenderSafely()
    {
        try { RenderLyrics(); }
        catch (Exception error)
        {
            if (!Diagnostics.Recoverable(error)) throw;
            Diagnostics.Log("lyric-render", error);
            lyrics = null;
            imported = null;
            importedKey = null;
            displayedLine = null;
            status = "歌词显示异常，正在重新读取…";
            retryAt = DateTime.UtcNow.AddSeconds(3);
        }
    }

    async Task RefreshSonora(Track latest, bool changed)
    {
        int revision = playerRevision;
        retryAt = DateTime.MaxValue;
        cacheCheckAt = DateTime.UtcNow.AddSeconds(3);
        if (changed)
        {
            status = "等待 Sonora 歌词";
            RenderLyrics();
        }
        string state = null;
        var result = await Task.Run(() => Sonora.ReadLyrics(latest, out state));
        if (closed || revision != playerRevision || track == null || latest.Key != track.Key) return;
        if (result != null)
        {
            ApplyCachedLyrics(latest, lyrics, result);
            return;
        }
        switch (state)
        {
            case "disabled": status = "Sonora 已关闭歌词"; break;
            case "missing": status = "Sonora 没有找到歌词"; break;
            case "failed": status = "Sonora 暂时无法获取歌词"; break;
            default:
                cacheCheckAt = DateTime.UtcNow.AddMilliseconds(500);
                return;
        }
        lyrics = null;
    }

    async Task RefreshCachedTiming(Track latest)
    {
        // Spotifast can write timed lyrics after its panel is opened mid-song.
        var plain = lyrics;
        cacheCheckAt = DateTime.UtcNow.AddSeconds(3);
        try
        {
            var cached = await Task.Run(() => Lookup.ReadLocal(latest));
            ApplyCachedLyrics(latest, plain, cached);
        }
        catch (Exception error) { if (!Diagnostics.Recoverable(error)) throw; Diagnostics.Log("local-cache-refresh", error); }
    }

    internal static bool NeedsLocalRefresh(Lyrics value)
    {
        return value == null || (!value.synced && !value.instrumental);
    }

    internal bool ApplyCachedLyrics(Track latest, Lyrics previous, Lyrics cached)
    {
        if (closed || track == null || track.Key != latest.Key || lyrics != previous || cached == null) return false;
        if (previous != null && cached.CacheSignature != null && cached.CacheSignature == previous.CacheSignature) return false;
        lyrics = cached;
        status = "";
        if (!NeedsLocalRefresh(cached))
        {
            retryAt = DateTime.MaxValue;
        }
        RenderLyrics();
        return true;
    }

    async Task RefreshLyrics(Track latest)
    {
        var request = new CancellationTokenSource();
        lookup = request;
        status = "正在查找歌词…";
        retryAt = DateTime.MaxValue;
        cacheCheckAt = DateTime.UtcNow.AddSeconds(3);
        RenderLyrics();
        try
        {
            var preview = new Progress<Lyrics>(available =>
            {
                if (closed || lookup != request || track == null || track.Key != latest.Key
                    || (lyrics != null && (lyrics.CacheSignature != null || !NeedsLocalRefresh(lyrics)))) return;
                lyrics = available;
                RenderSafely();
            });
            var result = await Task.Run(() => Lookup.Find(latest, request.Token, preview));
            if (closed || request.IsCancellationRequested || lookup != request || track == null || track.Key != latest.Key) return;
            // A late network response must not replace locally discovered synced lyrics.
            if (lyrics != null && (lyrics.CacheSignature != null || !NeedsLocalRefresh(lyrics))) return;
            lyrics = result ?? lyrics;
            status = "没有找到歌词";
            if (lyrics == null) retryAt = DateTime.UtcNow.AddSeconds(20);
            cacheCheckAt = DateTime.UtcNow.AddSeconds(3);
        }
        catch (Exception error)
        {
            if (!Diagnostics.Recoverable(error)) throw;
            if (closed || request.IsCancellationRequested || lookup != request || track == null || track.Key != latest.Key
                || (lyrics != null && (lyrics.CacheSignature != null || !NeedsLocalRefresh(lyrics)))) return;
            Diagnostics.Log("lyric-lookup", error);
            status = "暂时无法获取歌词";
            retryAt = DateTime.UtcNow.AddSeconds(20);
            cacheCheckAt = DateTime.UtcNow.AddSeconds(3);
        }
        finally
        {
            if (lookup == request) lookup = null;
            request.Dispose();
        }
    }

    public static int ActiveLine(List<Line> lines, long position)
    {
        int low = 0, high = lines.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (lines[middle].at_ms <= position) low = middle + 1;
            else high = middle;
        }
        return low - 1;
    }

    void RenderLyrics()
    {
        var selected = CurrentLyrics();
        string trackText = track == null ? "桌面歌词" : track.DisplayLabel(preferences.SimplifiedLyrics);
        string sourceText = track == null ? "" : (!track.Playing ? "已暂停" : (selected == null ? "" : selected.Source));
        string currentText = track == null ? "等待 " + (preferences.PreferredPlayer.HasValue
            ? preferences.PreferredPlayer.ToString() : "Sonora 或 Spotifast") + " 播放" : status;
        string nextText = "";
        int prefix = -1;
        int fillEnd = -1;
        double fraction = 0;
        bool plain = selected != null && !selected.instrumental && !selected.synced && selected.lines.Count > 0;
        plainNavigation.Visibility = plain && !preferences.Locked ? Visibility.Visible : Visibility.Collapsed;
        if (track != null && selected != null)
        {
            if (selected.instrumental) currentText = "纯音乐";
            else if (selected.synced && selected.lines.Count > 0)
            {
                long position = (long)timeline.Position(clock.Elapsed.TotalMilliseconds);
                if (track.Duration > 0) position = Math.Min(track.Duration, position);
                position += preferences.OffsetMs;
                var lines = selected.lines;
                int active = ActiveLine(lines, position);
                bool simplify = preferences.SimplifiedLyrics;
                currentText = active < 0 || string.IsNullOrWhiteSpace(lines[active].text)
                    ? "♪" : lines[active].DisplayText(simplify);
                if (preferences.Karaoke && active >= 0 && currentText != "♪")
                {
                    var line = lines[active];
                    if (line.Segments != null)
                    {
                        prefix = line.DisplayOffset(TimedPrefix(line, position), simplify);
                        if (track.Playing) sourceText = "字词同步";
                    }
                    else
                    {
                        long start = line.at_ms.Value;
                        long end = active + 1 < lines.Count ? lines[active + 1].at_ms.Value : track.Duration;
                        PrepareTextElements(currentText);
                        long span = Math.Max(1, Math.Min(end - start, Math.Max(1400, textElements.Length * 420L)));
                        double progress = Math.Min(textElements.Length, (position - start) * (double)textElements.Length / span);
                        int count = (int)progress;
                        prefix = count == textElements.Length ? currentText.Length : textElements[count];
                        if (count < textElements.Length)
                        {
                            fillEnd = count + 1 == textElements.Length ? currentText.Length : textElements[count + 1];
                            fraction = progress - count;
                        }
                        if (track.Playing) sourceText = "逐字估算";
                    }
                }
                for (int i = active + 1; i < lines.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(lines[i].text)) continue;
                    nextText = lines[i].DisplayText(simplify);
                    break;
                }
            }
            else if (plain)
            {
                plainIndex = Math.Min(plainIndex, selected.lines.Count - 1);
                currentText = selected.lines[plainIndex].DisplayText(preferences.SimplifiedLyrics);
                nextText = plainIndex + 1 < selected.lines.Count
                    ? selected.lines[plainIndex + 1].DisplayText(preferences.SimplifiedLyrics) : "";
                sourceText = "纯文本 " + (plainIndex + 1) + "/" + selected.lines.Count;
            }
        }

        if (!preferences.Locked && track != null && track.Player == PlayerKind.Sonora &&
            !sourceText.StartsWith("Sonora", StringComparison.Ordinal))
            sourceText = sourceText.Length == 0 ? "Sonora" : "Sonora · " + sourceText;
        if (preferences.Locked)
            sourceText = hotkeyRegistered ? "鼠标穿透 · Ctrl+Alt+L" : "鼠标穿透 · 点击锁图标解锁";
        if (title.Text != trackText)
        {
            title.Text = trackText;
            title.ToolTip = trackText;
        }
        if (source.Text != sourceText) source.Text = sourceText;
        UpdateTransport();
        DrawCurrentLine(currentText, prefix, fillEnd, fraction);
        if (next.Text != nextText) next.Text = nextText;
    }

    void PrepareTextElements(string text)
    {
        if (segmentedText == text) return;
        segmentedText = text;
        textElements = StringInfo.ParseCombiningCharacters(text);
    }

    void DrawCurrentLine(string text, int prefix, int fillEnd, double fraction)
    {
        bool highlighting = prefix >= 0;
        if (displayedLine != text || displayedHighlight != highlighting)
        {
            displayedLine = text;
            displayedHighlight = highlighting;
            if (!highlighting)
            {
                current.Text = text;
                glyphPaint = null;
                return;
            }

            PrepareTextElements(text);
            current.Inlines.Clear();
            glyphPaint = new LinearGradientBrush[textElements.Length];
            for (int i = 0; i < glyphPaint.Length; i++)
            {
                int start = textElements[i];
                int end = i + 1 < textElements.Length ? textElements[i + 1] : text.Length;
                var stops = new GradientStopCollection
                {
                    new GradientStop(highlight.Color, -0.16), new GradientStop(lyricColor, 0)
                };
                var paint = new LinearGradientBrush(stops, new Point(0, 0.5), new Point(1, 0.5));
                glyphPaint[i] = paint;
                current.Inlines.Add(new Run(text.Substring(start, end - start)) { Foreground = paint });
            }
        }
        if (!highlighting) return;

        for (int i = 0; i < glyphPaint.Length; i++)
        {
            int start = textElements[i];
            double edge = (start < prefix ? 1 : start < fillEnd ? fraction : 0) * 1.16;
            var stops = glyphPaint[i].GradientStops;
            if (stops[1].Offset == edge) continue;
            stops[0].Offset = edge - 0.16;
            stops[1].Offset = edge;
        }
    }

    Lyrics CurrentLyrics()
    {
        if (track == null) return null;
        return track.Key == importedKey ? imported : lyrics;
    }

    bool MovePlain(int step)
    {
        var selected = CurrentLyrics();
        if (selected == null || selected.synced || selected.instrumental || selected.lines.Count == 0) return false;
        plainIndex = Math.Max(0, Math.Min(selected.lines.Count - 1, plainIndex + step));
        RenderLyrics();
        return true;
    }

    public static int TimedPrefix(Line line, long position)
    {
        int prefix = line.Segments[0].Start;
        for (int i = 0; i < line.Segments.Count && line.Segments[i].At <= position; i++)
            prefix = i + 1 < line.Segments.Count ? line.Segments[i + 1].Start : line.text.Length;
        return prefix;
    }
}

static class Diagnostics
{
    static readonly object Gate = new object();
    static string lastError;
    static DateTime lastAt;
    internal static bool Recoverable(Exception error)
    {
        return !(error is OutOfMemoryException || error is StackOverflowException || error is AccessViolationException
            || error is ThreadAbortException || error is AppDomainUnloadedException);
    }

    internal static void Log(string context, Exception error)
    {
        try
        {
            lock (Gate)
            {
                string key = context + ":" + error.GetType().FullName + ":" + error.Message;
                if (lastError == key && DateTime.UtcNow - lastAt < TimeSpan.FromMinutes(1)) return;
                lastError = key;
                lastAt = DateTime.UtcNow;
                string path = Path.Combine(Path.GetDirectoryName(typeof(Diagnostics).Assembly.Location), "hud-errors.log");
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
                {
                    File.Copy(path, path + ".previous", true);
                    File.WriteAllText(path, "");
                }
                string detail = error.ToString();
                if (detail.Length > 16000) detail = detail.Substring(0, 16000);
                File.AppendAllText(path, DateTime.UtcNow.ToString("o") + " [" + context + "] " + detail + Environment.NewLine);
            }
        }
        catch (Exception) { /* Logging must never terminate the overlay. */ }
    }

    internal static void Dispatch(Dispatcher dispatcher, Action action)
    {
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        try
        {
            dispatcher.BeginInvoke(new Action(() =>
            {
                try { action(); }
                catch (Exception error) { if (!Recoverable(error)) throw; Log("instance-command", error); }
            }));
        }
        catch (InvalidOperationException error) { Log("dispatcher-shutdown", error); }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (sender, eventArgs) =>
            Diagnostics.Log("unhandled", eventArgs.ExceptionObject as Exception ?? new Exception("Unknown fatal exception"));
        TaskScheduler.UnobservedTaskException += (sender, eventArgs) => Diagnostics.Log("unobserved-task", eventArgs.Exception);
        if (args.Length == 2 && args[0] == "--check")
        {
            try
            {
                var track = PlayerHub.Read(Preferences.Load().PreferredPlayer, null);
                if (track == null) { File.WriteAllText(args[1], "No active player"); return 1; }
                var lyrics = Lookup.Find(track, CancellationToken.None).GetAwaiter().GetResult();
                int active = lyrics == null || !lyrics.synced ? -1 : Hud.ActiveLine(lyrics.lines, track.Position);
                File.WriteAllText(args[1], track.Player + " | " + string.Format(
                    "{0} | {1} | playing={2} | position={3} | source={4} | synced={5} | lines={6} | activeIndex={7}",
                    track.Title, track.Artist, track.Playing, track.Position,
                    lyrics == null ? "none" : lyrics.Source, lyrics != null && lyrics.synced,
                    lyrics == null ? 0 : lyrics.lines.Count, active));
                return lyrics != null ? 0 : 2;
            }
            catch (Exception error) { File.WriteAllText(args[1], error.ToString()); return 3; }
        }

        bool first;
        using (var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\SpotifastLyricsHud.Show"))
        using (var quitRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\SpotifastLyricsHud.Quit"))
        using (var instance = new Mutex(true, "Local\\SpotifastLyricsHud", out first))
        {
            if (args.Length == 1 && args[0] == "--quit")
            {
                quitRequest.Set();
                return 0;
            }
            if (!first)
            {
                showRequest.Set();
                return 0;
            }
            var preferences = Preferences.Load();
            var app = new Application();
            app.DispatcherUnhandledException += (sender, eventArgs) => Diagnostics.Log("dispatcher-unhandled", eventArgs.Exception);
            var hud = new Hud(preferences);
            var listener = ThreadPool.RegisterWaitForSingleObject(showRequest,
                (state, timedOut) => Diagnostics.Dispatch(app.Dispatcher, hud.ShowFromTray),
                null, Timeout.Infinite, false);
            var exitListener = ThreadPool.RegisterWaitForSingleObject(quitRequest,
                (state, timedOut) => Diagnostics.Dispatch(app.Dispatcher, hud.Close),
                null, Timeout.Infinite, false);
            try { return app.Run(hud); }
            finally
            {
                listener.Unregister(null);
                exitListener.Unregister(null);
            }
        }
    }
}
