using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

enum PlayerKind { Spotifast, Sonora }

static class PlayerHub
{
    internal static Track Choose(Track spotifast, Track sonora, PlayerKind? previous)
    {
        if (sonora == null) return spotifast;
        if (spotifast == null) return sonora;
        if (spotifast.Playing != sonora.Playing) return sonora.Playing ? sonora : spotifast;
        return previous == PlayerKind.Spotifast ? spotifast : sonora;
    }

    internal static Track Read(PlayerKind? preferred, PlayerKind? previous)
    {
        var sonora = preferred == PlayerKind.Spotifast ? null : Sonora.Read();
        if (preferred == PlayerKind.Sonora || (sonora != null && sonora.Playing && previous != PlayerKind.Spotifast))
            return sonora;

        // A paused Sonora can stay open for hours. Don't continually launch a second
        // player's command line if the desktop client isn't running.
        var clients = Process.GetProcessesByName("spotifast");
        foreach (var client in clients) client.Dispose();
        Track spotifast = null;
        if (clients.Length != 0)
        {
            try { spotifast = Spotifast.Read(); }
            catch (System.ComponentModel.Win32Exception) { }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }
        return Choose(spotifast, sonora, previous);
    }

    public static void Send(PlayerKind player, string command)
    {
        if (player == PlayerKind.Sonora) Sonora.Send(command);
        else Spotifast.Send(command);
    }
}

static class Sonora
{
    // Sonora's local CLI protocol, crates/cli/src/wire.rs. One UTF-8 JSON line per
    // request. The player resolves its own provider, account and selected lyrics.
    const int Protocol = 2;
    const int MaxBytes = 4 * 1024 * 1024;
    const string CurrentRequest = "{\"playback\":\"current-track\"}";
    const string LyricsRequest = "\"lyrics\"";

    sealed class Reply<T> { public int v { get; set; } public T body { get; set; } }
    sealed class Payload { public Data value { get; set; } }
    sealed class Data
    {
        public Current current { get; set; }
        public Page lyrics { get; set; }
    }
    sealed class Current
    {
        public string state { get; set; }
        public string provider { get; set; }
        public Song track { get; set; }
        public long position { get; set; }
    }
    sealed class Song
    {
        public string id { get; set; }
        public string title { get; set; }
        public string[] artists { get; set; }
        public string album { get; set; }
        public string cover { get; set; }
        public long duration { get; set; }
    }
    sealed class Page
    {
        public string state { get; set; }
        public string source { get; set; }
        public bool synced { get; set; }
        public bool instrumental { get; set; }
        public Row[] lines { get; set; }
    }
    sealed class Row { public long? start_ms { get; set; } public string text { get; set; } }

    static async Task<string> Exchange(NamedPipeClientStream pipe, string body)
    {
        var bytes = Encoding.UTF8.GetBytes("{\"v\":" + Protocol + ",\"body\":" + body + "}\n");
        await pipe.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
        var buffer = new byte[4096];
        using (var result = new MemoryStream())
        {
            while (result.Length < MaxBytes)
            {
                int count = await pipe.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (count == 0) return null;
                int newline = Array.IndexOf(buffer, (byte)'\n', 0, count);
                result.Write(buffer, 0, newline < 0 ? count : newline);
                if (newline >= 0) return Encoding.UTF8.GetString(result.GetBuffer(), 0, (int)result.Length);
            }
        }
        return null;
    }

    // Called on a worker. Close on timeout, including while the player is exiting.
    const string PipeName = "sonora.sock";
    static string Request(string body, string pipeName = PipeName)
    {
        try
        {
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                // A single attempt keeps Spotifast-only setups from waiting on a missing pipe.
                pipe.Connect(body == CurrentRequest ? 0 : 100);
                var pending = Exchange(pipe, body);
                if (pending.Wait(body == CurrentRequest ? 450 : 1500)) return pending.Result;
                pending.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (TimeoutException) { }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        catch (AggregateException error)
        {
            if (!error.Flatten().InnerExceptions.All(e => e is IOException || e is ObjectDisposedException)) throw;
        }
        return null;
    }

    static T Decode<T>(string text) where T : class
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var json = new JavaScriptSerializer { MaxJsonLength = MaxBytes };
            var reply = json.Deserialize<Reply<T>>(text);
            return reply != null && reply.v == Protocol ? reply.body : null;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (FormatException) { }
        catch (OverflowException) { }
        return null;
    }

    internal static Track ParseCurrent(string response)
    {
        var body = Decode<Payload>(response);
        var data = body == null || body.value == null ? null : body.value.current;
        if (data == null || data.track == null || string.IsNullOrWhiteSpace(data.track.title)
            || (data.state != "playing" && data.state != "paused" && data.state != "loading")) return null;
        var song = data.track;
        if (data.position < 0 || data.position > long.MaxValue / 1000
            || song.duration < 0 || song.duration > long.MaxValue / 1000) return null;
        return new Track
        {
            Player = PlayerKind.Sonora, PlayerId = (data.provider ?? "") + ":" + (song.id ?? ""),
            Title = song.title, Artist = string.Join(", ", (song.artists ?? new string[0]).Where(a => !string.IsNullOrWhiteSpace(a))),
            Album = song.album ?? "", Cover = song.cover ?? "", Playing = data.state == "playing",
            Position = data.position * 1000, Duration = song.duration * 1000
        };
    }

    internal static Lyrics ParseLyrics(string response)
    {
        string state;
        return ParseLyrics(response, out state);
    }

    internal static Lyrics ParseLyrics(string response, out string state)
    {
        var body = Decode<Payload>(response);
        var page = body == null || body.value == null ? null : body.value.lyrics;
        state = page == null ? null : page.state;
        if (page == null || (page.state != "ready" && page.state != "instrumental")) return null;
        var lines = (page.lines ?? new Row[0]).Where(r => r != null)
            .Select(r => new Line { text = r.text ?? "", at_ms = r.start_ms }).ToList();
        var found = new Lyrics
        {
            lines = lines, synced = page.synced, instrumental = page.instrumental || page.state == "instrumental"
        };
        string source = string.IsNullOrWhiteSpace(page.source) ? "Sonora" : "Sonora · " + page.source;
        // Exclude the changing current/next fields from the cache signature.
        return Lookup.CleanCached(new Cache { found = found }, "sonora", source);
    }

    internal static Track Read() { return ParseCurrent(Request(CurrentRequest)); }

    internal static Lyrics ReadLyrics(Track expected)
    {
        string state;
        return ReadLyrics(expected, out state);
    }

    internal static Lyrics ReadLyrics(Track expected, out string state)
    {
        // The lyrics reply has no track ID. Check both sides of the query to avoid
        // assigning the next track's lines to this track during rapid skips.
        string status = null;
        bool verified;
        var result = ReadLyrics(expected, Read, () => ParseLyrics(Request(LyricsRequest), out status), out verified);
        state = verified ? status : null;
        return result;
    }

    internal static Lyrics ReadLyrics(Track expected, Func<Track> read, Func<Lyrics> lyrics, out bool verified)
    {
        verified = false;
        var before = read();
        if (before == null || expected.Key != before.Key) return null;
        var result = lyrics();
        var after = read();
        verified = after != null && expected.Key == after.Key;
        return verified ? result : null;
    }

    internal static string Command(string command)
    {
        switch (command)
        {
            case "previous": return "previous";
            case "play-pause": return "toggle";
            case "next": return "next";
            default: throw new ArgumentException("Unknown playback command.", "command");
        }
    }

    internal static void Send(string command, string pipeName = PipeName)
    {
        // A timeout is ambiguous. Never send a toggle or skip twice.
        string reply = Request("{\"playback\":\"" + Command(command) + "\"}", pipeName);
        if (Decode<string>(reply) != "done") throw new IOException("Sonora 未确认播放控制，请检查播放器。");
    }
}
