using Gelato.Services;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Gelato.Tests;

/// <summary>
/// A debrid proxy answers a file that isn't ready with a short placeholder clip, and the probe
/// describes that clip. The cache must not keep it: not on save, and not when an entry is read.
/// </summary>
[Collection("Media-info cache")]
public class ProbeFitTests
{
    private static readonly long Min = TimeSpan.TicksPerMinute;
    private const string Name = "[ARC] Mushishi Zoku Shou - Suzu no Shizuku - S02E23-E24 [BD 1080p 10-bit x265 FLAC].mkv";

    // The entry the film had: 30 s, 720p, silent H.264 in mp4 at 4908 bit/s, keyed to a 2.75 GB file.
    private static MediaInfoCache.Entry Placeholder() =>
        new(300_000_000, "mov,mp4,m4a,3gp,3g2,mj2", null, 4908, 1280, 720, 0, false,
            [new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264" }]);

    // The real file: 47:07 HEVC with FLAC.
    private static MediaInfoCache.Entry Real() =>
        new(28_278_250_000, "mkv", null, 4_640_000, 1920, 1080, 0, true,
            [
                new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "hevc" },
                new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "flac" },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Codec = "ass" },
            ]);

    private const long FileSize = 2_748_808_739;
    private static readonly long TitleRuntime = 47 * Min;

    [Fact]
    public void ThePlaceholderClipDoesNotFitTheFile() =>
        Assert.NotNull(MediaInfoCache.Misfit(Placeholder(), FileSize, TitleRuntime, Name));

    [Fact]
    public void TheRealProbeFits() => Assert.Null(MediaInfoCache.Misfit(Real(), FileSize, TitleRuntime, Name));

    [Fact]
    public void EachRuleAloneRejectsThePlaceholder()
    {
        // Runtime only: far shorter than the title.
        Assert.NotNull(MediaInfoCache.Misfit(Placeholder(), null, TitleRuntime, null));
        // Size only: 30 s at 4908 bit/s is about 18 KB of a 2.75 GB file.
        Assert.NotNull(MediaInfoCache.Misfit(Placeholder(), FileSize, null, null));
        // Name only: silent, while the release names FLAC.
        Assert.NotNull(MediaInfoCache.Misfit(Placeholder(), null, null, Name));
        // The 8 s clip at about 410 kbit/s, keyed to a 1.27 GB file.
        var eight = Placeholder() with { RunTimeTicks = 80_000_000, TotalBitrate = 410_052 };
        Assert.NotNull(MediaInfoCache.Misfit(eight, 1_272_651_020, null, null));
    }

    [Fact]
    public void UnknownSizeRuntimeAndNameAreNotHeldAgainstAProbe()
    {
        Assert.Null(MediaInfoCache.Misfit(Placeholder(), null, null, null));
        Assert.Null(MediaInfoCache.Misfit(Placeholder() with { TotalBitrate = null }, FileSize, null, null));
        Assert.Null(MediaInfoCache.Misfit(Placeholder(), 0, 0, ""));
        Assert.Null(MediaInfoCache.Misfit(Placeholder(), null, null, "Some.Film.2020.1080p.WEB.x264.mkv"));
    }

    [Theory]
    // A film in two parts, a double episode filed as one: half or twice the title's runtime fits.
    [InlineData(23.5, 47.0, true)]
    [InlineData(94.0, 47.0, true)]
    // A tenth of the title's runtime or more fits; less doesn't.
    [InlineData(4.8, 47.0, true)]
    [InlineData(4.6, 47.0, false)]
    public void RuntimeMustBeAtLeastATenthOfTheTitles(double probeMinutes, double titleMinutes, bool fits)
    {
        var e = Real() with { RunTimeTicks = (long)(probeMinutes * Min) };
        Assert.Equal(fits, MediaInfoCache.Misfit(e, null, (long)(titleMinutes * Min), null) is null);
    }

    [Theory]
    // A probe under 2 minutes must describe at least 1 % of the file; placeholders describe 0.2 %
    // or less. A probe of 2 minutes or more is never judged by the size alone.
    [InlineData(0.5, 0.011, true)]
    [InlineData(0.5, 0.009, false)]
    [InlineData(1.9, 0.002, false)]
    [InlineData(2.0, 0.002, true)]
    [InlineData(47.0, 0.002, true)]
    public void AShortProbeMustDescribeAtLeastOnePercentOfTheFile(double probeMinutes, double share, bool fits)
    {
        var e = Real() with { RunTimeTicks = (long)(probeMinutes * Min) };
        var described = e.RunTimeTicks / (double)TimeSpan.TicksPerSecond * e.TotalBitrate!.Value / 8;
        Assert.Equal(fits, MediaInfoCache.Misfit(e, (long)(described / share), null, null) is null);
    }

    [Fact]
    public void ARealEpisodeKeyedToAWholePacksSizeFits()
    {
        // A 24-minute episode at 2.5 Mbit/s (450 MB), where the add-on gave the size of the
        // 150-episode pack it is in (67.5 GB): the probe describes under 1 % of that.
        var episode = Real() with { RunTimeTicks = 24 * Min, TotalBitrate = 2_500_000 };
        const long packSize = 150L * 450_000_000;
        const string name = "[Group] Long Show - 101 (1080p x264 AAC).mkv";
        Assert.Null(MediaInfoCache.Misfit(episode, packSize, 24 * Min, name));

        MediaInfoCache.Clear();
        try
        {
            MediaInfoCache.Put($"pack:s{packSize}", episode);
            Assert.NotNull(MediaInfoCache.GetFitting($"pack:s{packSize}", packSize, 24 * Min, name, out var why));
            Assert.Null(why);
        }
        finally
        {
            MediaInfoCache.Clear();
        }
    }

    [Theory]
    [InlineData("Film.2020.1080p.BluRay.DDP5.1.x264.mkv", true)]
    [InlineData("Film.2020.1080p.WEB.AAC2.0.H.264.mkv", true)]
    [InlineData("[Group] Show - 01 (1080p HEVC Opus) [Dual Audio].mkv", true)]
    [InlineData("Film 2020 1080p TrueHD Atmos 7.1.mkv", true)]
    [InlineData("Film.2020.2160p.DTS-HD.MA.mkv", true)]
    [InlineData("Show.S01E05.1080p.WEB.x264.mkv", false)]
    [InlineData("Atmosphere.2020.1080p.mkv", false)]
    [InlineData("Kidd.v2.0.1080p.mkv", false)]
    public void ASilentProbeIsRejectedOnlyWhenTheNameNamesAnAudioFormat(string name, bool rejected) =>
        Assert.Equal(rejected, MediaInfoCache.Misfit(Placeholder(), null, null, name) is not null);

    [Fact]
    public void AnEntryThatDoesNotFitIsDroppedWhenRead()
    {
        MediaInfoCache.Clear();
        try
        {
            MediaInfoCache.Put("bad:s1", Placeholder());
            MediaInfoCache.Put("good:s2", Real());
            Assert.Null(MediaInfoCache.GetFitting("bad:s1", FileSize, TitleRuntime, Name, out var why));
            Assert.NotNull(why);
            Assert.Null(MediaInfoCache.Get("bad:s1")); // gone: the file is probed again
            Assert.NotNull(MediaInfoCache.GetFitting("good:s2", FileSize, TitleRuntime, Name, out why));
            Assert.Null(why);
            // Nothing known about the file: the entry is kept and used.
            Assert.NotNull(MediaInfoCache.GetFitting("good:s2", null, null, null, out _));
            Assert.Null(MediaInfoCache.GetFitting("missing:s3", FileSize, TitleRuntime, Name, out why));
            Assert.Null(why);
        }
        finally
        {
            MediaInfoCache.Clear();
        }
    }

    [Fact]
    public void ADroppedEntryLeavesTheFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gelato-cache-" + Guid.NewGuid());
        try
        {
            MediaInfoCache.Reset();
            MediaInfoCache.Init(dir);
            MediaInfoCache.Put("bad:s1", Placeholder()); // first write goes straight out
            var file = Path.Combine(dir, "media-info-cache.json");
            Assert.Contains("bad:s1", File.ReadAllText(file));
            MediaInfoCache.GetFitting("bad:s1", FileSize, null, null, out _);
            Assert.True(MediaInfoCache.Dirty);
            MediaInfoCache.Flush();
            Assert.DoesNotContain("bad:s1", File.ReadAllText(file));
        }
        finally
        {
            MediaInfoCache.Reset();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LoadingTheFileDropsPlaceholdersByTheSizeInTheirKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gelato-cache-" + Guid.NewGuid());
        try
        {
            MediaInfoCache.Reset();
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, "media-info-cache.json"),
                System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, MediaInfoCache.Entry>
                {
                    [$"bad:s{FileSize}"] = Placeholder(),
                    [$"good:s{FileSize}"] = Real(),
                    ["indexed:3"] = Placeholder(), // no size in the key: checked when read
                    // A real 24-minute episode keyed to a 150-episode pack's size: kept.
                    ["pack:s67500000000"] = Real() with { RunTimeTicks = 24 * Min, TotalBitrate = 2_500_000 },
                })
            );
            MediaInfoCache.Init(dir);
            Assert.Null(MediaInfoCache.Get($"bad:s{FileSize}"));
            Assert.NotNull(MediaInfoCache.Get($"good:s{FileSize}"));
            Assert.NotNull(MediaInfoCache.Get("pack:s67500000000"));
            Assert.NotNull(MediaInfoCache.Get("indexed:3"));
        }
        finally
        {
            MediaInfoCache.Reset();
            Directory.Delete(dir, true);
        }
    }
}
