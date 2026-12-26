using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;

static class SonoraChecks
{
    static void Require(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new Exception("Sonora check failed at line " + line);
    }

    static Track Current(string value)
    {
        return Sonora.ParseCurrent("{\"v\":2,\"body\":{\"value\":{\"current\":" + value + "}}}");
    }

    static Lyrics LyricsPage(string value)
    {
        return Sonora.ParseLyrics("{\"v\":2,\"body\":{\"value\":{\"lyrics\":" + value + "}}}");
    }

    static void CheckCommand(string button, string expected)
    {
        string name = "HudChecks-" + Guid.NewGuid().ToString("N");
        using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            var connected = server.WaitForConnectionAsync();
            var send = Task.Run(() => Sonora.Send(button, name));
            Require(connected.Wait(3000));
            var request = new StreamReader(server, Encoding.UTF8).ReadLineAsync();
            Require(request.Wait(1500));
            Require(request.Result == "{\"v\":2,\"body\":{\"playback\":\"" + expected + "\"}}");
            byte[] reply = Encoding.UTF8.GetBytes("{\"v\":2,\"body\":\"done\"}\n");
            server.Write(reply, 0, reply.Length);
            Require(send.Wait(3000));
        }
    }

    static void CheckClock()
    {
        var timeline = new PlaybackTimeline();
        var track = new Track { Playing = true, Player = PlayerKind.Sonora, Position = 3000 };
        double prior = 0;
        for (int ms = 0; ms <= 4000; ms += 200)
        {
            track.Position = 3000 + (ms + 350) / 1000 * 1000;
            timeline.Update(track, ms, ms == 0);
            Require(timeline.Position(ms) >= prior);
            if (ms >= 1000) Require(Math.Abs(timeline.Position(ms) - ms - 3350) <= 105);
            prior = timeline.Position(ms + 180);
        }
        track.Playing = false;
        timeline.Update(track, 4200, false);
        Require(timeline.Position(4200) == timeline.Position(5400));
        track.Playing = true;
        track.Position = 1000;
        timeline.Update(track, 5500, false);
        Require(timeline.Position(5500) == 1000);
        track.Position = 91000;
        timeline.Update(track, 5700, false);
        Require(timeline.Position(5700) == 91000);
    }

    public static void Run()
    {
        const string current = @"{""state"":""playing"",""provider"":""spotify"",""position"":60,
            ""track"":{""id"":""test-id"",""title"":""Test"",""artists"":[""One"",""Two""],
                       ""album"":""Album"",""cover"":""test"",""duration"":248}}";
        var sonora = Current(current);
        Require(sonora != null && sonora.Player == PlayerKind.Sonora && sonora.Playing);
        Require(sonora.Title == "Test" && sonora.Artist == "One, Two" && sonora.Album == "Album");
        Require(sonora.Position == 60000 && sonora.Duration == 248000);
        Require(sonora.Key.Contains("spotify") && sonora.Key.Contains("test-id"));
        var paused = Current(current.Replace("playing", "paused"));
        Require(paused != null && !paused.Playing && paused.Key == sonora.Key);
        Require(Current(@"{""state"":""stopped"",""track"":null}") == null);
        Require(Current("null") == null);
        Require(Sonora.ParseCurrent("{\"v\":3,\"body\":{\"value\":{\"current\":" + current + "}}}") == null);
        Require(Sonora.ParseCurrent("{") == null);

        var spotifast = new Track { Playing = true };
        Require(spotifast.Player == PlayerKind.Spotifast);
        Require(PlayerHub.Choose(null, null, null) == null);
        Require(PlayerHub.Choose(null, paused, PlayerKind.Spotifast) == paused);
        Require(PlayerHub.Choose(spotifast, null, PlayerKind.Sonora) == spotifast);
        Require(PlayerHub.Choose(spotifast, paused, PlayerKind.Sonora) == spotifast);
        Require(PlayerHub.Choose(spotifast, sonora, null) == sonora);
        Require(PlayerHub.Choose(spotifast, sonora, PlayerKind.Spotifast) == spotifast);
        spotifast.Playing = false;
        Require(PlayerHub.Choose(spotifast, sonora, PlayerKind.Spotifast) == sonora);
        Require(PlayerHub.Choose(spotifast, paused, PlayerKind.Sonora) == paused);
        Require(PlayerHub.Choose(spotifast, paused, PlayerKind.Spotifast) == spotifast);

        const string first = @"{""start_ms"":100,""text"":""First""}";
        const string second = @"{""start_ms"":2300,""text"":""Second""}";
        const string timed = @"{""state"":""ready"",""source"":""LrcLib"",""synced"":true,
            ""instrumental"":false,""truncated"":false,""lines"":[" + first + "," + second + "],";
        var lyrics = LyricsPage(timed + @"""current"":" + first + @",""next"":" + second + "}");
        var advanced = LyricsPage(timed + @"""current"":" + second + @",""next"":null}");
        Require(lyrics != null && lyrics.synced && !lyrics.instrumental && lyrics.lines.Count == 2);
        Require(lyrics.lines[0].at_ms == 100 && lyrics.lines[1].at_ms == 2300 && lyrics.lines[1].text == "Second");
        Require(lyrics.Source.Contains("Sonora") && lyrics.Source.Contains("LrcLib"));
        Require(!string.IsNullOrEmpty(lyrics.CacheSignature) && advanced != null
            && lyrics.CacheSignature == advanced.CacheSignature);
        var plain = LyricsPage(@"{""state"":""ready"",""source"":""LrcLib"",""synced"":false,
            ""lines"":[{""start_ms"":null,""text"":""Demo""}]}");
        Require(plain != null && !plain.synced && plain.lines.Count == 1
            && plain.lines[0].at_ms == null && plain.lines[0].text == "Demo");
        var instrumental = LyricsPage(@"{""state"":""instrumental"",""instrumental"":true}");
        Require(instrumental != null && instrumental.instrumental);
        Require(LyricsPage(@"{""state"":""missing""}") == null);
        Require(LyricsPage(@"{""state"":""loading""}") == null);
        Require(Sonora.ParseLyrics("{") == null);

        var different = Current(current.Replace("test-id", "another-id"));
        int reads = 0;
        bool verified;
        Require(Sonora.ReadLyrics(sonora, () => reads++ == 0 ? sonora : different, () => lyrics, out verified) == null && !verified);
        Require(Sonora.ReadLyrics(sonora, () => paused, () => lyrics, out verified) == lyrics && verified);
        Require(Lookup.Find(sonora, System.Threading.CancellationToken.None, null, t => null)
            .GetAwaiter().GetResult() == null);
        CheckClock();
        CheckCommand("previous", "previous");
        CheckCommand("play-pause", "toggle");
        CheckCommand("next", "next");
        bool rejected = false;
        try { Sonora.Command("unknown"); }
        catch (ArgumentException) { rejected = true; }
        Require(rejected);
        Console.WriteLine("Sonora playback, player selection, lyric states, cache and command checks passed.");
    }
}
