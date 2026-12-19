using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Emby.Naming.Common;
using Emby.Naming.Video;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.QualityGate.Configuration;
using Jellyfin.Plugin.QualityGate.Library;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.QualityGate.Tests;

[Collection(PluginInstanceCollection.Name)]
public class VersionGroupingResolverTests : IDisposable
{
    private readonly Plugin _plugin;
    private readonly string _tempDir;
    private readonly VersionGroupingResolver _resolver;

    public VersionGroupingResolverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "qg-vg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);

        var appPaths = new Mock<IApplicationPaths>();
        appPaths.SetReturnsDefault<string>(_tempDir);
        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer.Setup(x => x.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>()))
            .Returns(new PluginConfiguration());
        _plugin = new Plugin(appPaths.Object, xmlSerializer.Object);

        var namingOptions = new NamingOptions();
        _resolver = new VersionGroupingResolver(
            namingOptions,
            new VideoListResolver(namingOptions),
            NullLogger<VersionGroupingResolver>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }

        GC.SuppressFinalize(this);
    }

    private void Enable(params string[] roots)
    {
        _plugin.Configuration.EnableVersionGrouping = true;
        _plugin.Configuration.VersionGroupingSuffixes = new List<string> { " - 720p" };
        _plugin.Configuration.VersionGroupingRoots = roots.ToList();
    }

    private void EnableShows(params string[] roots)
    {
        Enable(roots);
        _plugin.Configuration.EnableTvVersionGrouping = true;
    }

    /// <summary>Creates real files, because the resolver is asked about a real directory listing.</summary>
    private List<FileSystemMetadata> Files(params string[] names)
    {
        var list = new List<FileSystemMetadata>();
        foreach (var name in names)
        {
            var full = Path.Combine(_tempDir, name);
            File.WriteAllText(full, string.Empty);
            list.Add(new FileSystemMetadata { FullName = full, Name = name, IsDirectory = false });
        }

        return list;
    }

    private Folder Parent() => new Folder { Path = _tempDir };

    private MultiItemResolverResult? Resolve(List<FileSystemMetadata> files, CollectionType? type = CollectionType.movies)
        => _resolver.ResolveMultiple(Parent(), files, type, Mock.Of<IDirectoryService>());

    [Fact]
    public void Priority_IsPluginSoItRunsBeforeTheDefaultResolvers()
    {
        Assert.Equal(ResolverPriority.Plugin, _resolver.Priority);
    }

    [Fact]
    public void ResolvePath_AlwaysDeclines()
    {
        // Grouping is only meaningful across a listing, never for one file on its own.
        Assert.Null(_resolver.ResolvePath(null!));
    }

    [Fact]
    public void Disabled_ClaimsNothing()
    {
        // The default configuration must leave every library exactly as Jellyfin resolves it.
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");
        Assert.Null(Resolve(files));
    }

    [Fact]
    public void NeitherMoviesNorShows_ClaimsNothing()
    {
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");
        Assert.Null(Resolve(files, CollectionType.musicvideos));
        Assert.Null(Resolve(files, CollectionType.homevideos));
        Assert.Null(Resolve(files, null));
    }

    [Fact]
    public void Episode_WithNoNumberJellyfinTrusts_GetsItsCopyAsAVersion()
    {
        // "T7/09 Title.mkv": Jellyfin cannot key this episode, so its copy used to stay an episode
        // of its own, numbered 720 from the suffix.
        EnableShows();
        var files = Files("09 Envia a Crane.mkv", "09 Envia a Crane - 720p.mp4");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var episode = Assert.IsType<Episode>(Assert.Single(result!.Items));
        Assert.Equal(Path.Combine(_tempDir, "09 Envia a Crane.mkv"), episode.Path);
        Assert.Equal(new[] { Path.Combine(_tempDir, "09 Envia a Crane - 720p.mp4") }, episode.LocalAlternateVersions);
        Assert.Empty(result.ExtraFiles);
    }

    [Fact]
    public void Episode_OriginalStaysPrimaryWhenOnlyTheCopyNamesAResolution()
    {
        // Jellyfin puts a name with a resolution first, which made the copy the primary version.
        EnableShows();
        var files = Files("Pokemon S19E43 - Title.mkv", "Pokemon S19E43 - Title - 720p.mkv");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var episode = Assert.IsType<Episode>(Assert.Single(result!.Items));
        Assert.Equal(Path.Combine(_tempDir, "Pokemon S19E43 - Title.mkv"), episode.Path);
        Assert.Equal(new[] { Path.Combine(_tempDir, "Pokemon S19E43 - Title - 720p.mkv") }, episode.LocalAlternateVersions);
    }

    [Fact]
    public void Season_EachEpisodeKeepsItsOwnCopy()
    {
        EnableShows();
        var files = Files(
            "Show S01E01.mkv",
            "Show S01E01 - 720p.mp4",
            "Show S01E02.mkv",
            "Show S01E02 - 720p.mp4",
            "Show S01E03.mkv");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        Assert.Equal(3, result!.Items.Count);
        Assert.All(result.Items, i => Assert.IsType<Episode>(i));
        Assert.DoesNotContain(result.Items, i => i.Path.Contains(" - 720p", StringComparison.Ordinal));
        foreach (var n in new[] { "01", "02" })
        {
            var episode = (Video)result.Items.Single(i => i.Path.EndsWith("S01E" + n + ".mkv", StringComparison.Ordinal));
            Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E" + n + " - 720p.mp4") }, episode.LocalAlternateVersions);
        }

        Assert.Empty(((Video)result.Items.Single(i => i.Path.EndsWith("S01E03.mkv", StringComparison.Ordinal))).LocalAlternateVersions);
        Assert.True(result.Items.All(i => i.IsInMixedFolder));
    }

    [Fact]
    public void Season_ACopyWithoutItsOriginalStaysAnEpisode()
    {
        EnableShows();
        var files = Files("Show S01E01.mkv", "Show S01E01 - 720p.mp4", "Show S01E02 - 720p.mp4");

        var result = Resolve(files, CollectionType.tvshows);

        // Until its original arrives, a lone copy is an episode as Jellyfin would make it.
        Assert.NotNull(result);
        Assert.Equal(2, result!.Items.Count);
        var episode = (Video)result.Items.Single(i => i.Path.EndsWith("S01E01.mkv", StringComparison.Ordinal));
        Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E01 - 720p.mp4") }, episode.LocalAlternateVersions);
        Assert.Contains(result.Items, i => i.Path == Path.Combine(_tempDir, "Show S01E02 - 720p.mp4"));
    }

    [Fact]
    public void Season_EveryFileIsAccountedFor()
    {
        EnableShows();
        var names = new[] { "Show S01E01.mkv", "Show S01E01 - 720p.mp4", "Show S01E02.mkv", "Show S01E03 - 720p.mp4", "Show S01E01-sample.mkv" };
        var files = Files(names);

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var seen = result!.Items.SelectMany(i =>
                new[] { i.Path }
                    .Concat(((Video)i).LocalAlternateVersions)
                    .Concat(((Video)i).AdditionalParts))
            .Concat(result.ExtraFiles.Select(f => f.FullName))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var name in names.Where(n => !n.Contains("sample", StringComparison.Ordinal)))
        {
            Assert.Contains(Path.Combine(_tempDir, name), seen);
        }
    }

    [Fact]
    public void Season_ACopyOfAnExtraIsHandedBackWithTheExtra()
    {
        EnableShows();
        var files = Files(
            "Show S01E01.mkv",
            "Show S01E01 - 720p.mp4",
            "Show S01E01-trailer.mkv",
            "Show S01E01-trailer - 720p.mkv");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var episode = (Video)Assert.Single(result!.Items);
        Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E01 - 720p.mp4") }, episode.LocalAlternateVersions);
        Assert.Contains(result.ExtraFiles, f => f.Name == "Show S01E01-trailer.mkv");
        Assert.Contains(result.ExtraFiles, f => f.Name == "Show S01E01-trailer - 720p.mkv");
    }

    [Fact]
    public void Season_OnlyCopiesOfExtras_ClaimsNothing()
    {
        EnableShows();
        var files = Files("Show S01E01.mkv", "Show S01E01-trailer.mkv", "Show S01E01-trailer - 720p.mkv");
        Assert.Null(Resolve(files, CollectionType.tvshows));
    }

    [Fact]
    public void Season_ACopyJoinsTheEpisodeEvenWhenItsOriginalIsAnotherVersion()
    {
        // Jellyfin groups the two originals itself; the copy of either one joins that episode.
        EnableShows();
        var files = Files("Show S01E01 2160p.mkv", "Show S01E01 1080p.mkv", "Show S01E01 1080p - 720p.mp4");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var episode = (Video)Assert.Single(result!.Items);
        Assert.Contains(Path.Combine(_tempDir, "Show S01E01 1080p - 720p.mp4"), episode.LocalAlternateVersions);
        Assert.DoesNotContain(" - 720p", episode.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Season_DiscImage_IsLeftToJellyfinWithoutBlockingOtherPairs()
    {
        EnableShows();
        var files = Files("Show S01E01.mkv", "Show S01E01 - 720p.mp4", "Show S01E02.iso");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var episode = (Video)Assert.Single(result!.Items);
        Assert.Equal(Path.Combine(_tempDir, "Show S01E01.mkv"), episode.Path);
        Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E01 - 720p.mp4") }, episode.LocalAlternateVersions);
        var extra = Assert.Single(result.ExtraFiles);
        Assert.Equal("Show S01E02.iso", extra.Name);
    }

    [Fact]
    public void Season_StubFile_IsLeftToJellyfinWithoutBlockingOtherPairs()
    {
        EnableShows();
        var files = Files("Show S01E01.mkv", "Show S01E01 - 720p.mp4", "Show S01E02.dvd.disc");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var episode = (Video)Assert.Single(result!.Items);
        Assert.Equal(Path.Combine(_tempDir, "Show S01E01.mkv"), episode.Path);
        Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E01 - 720p.mp4") }, episode.LocalAlternateVersions);
        var extra = Assert.Single(result.ExtraFiles);
        Assert.Equal("Show S01E02.dvd.disc", extra.Name);
    }

    [Fact]
    public void Season_ThreeDFormatIsCarriedOntoTheEpisode()
    {
        EnableShows();
        var files = Files("Show S01E01 3d hsbs.mkv", "Show S01E01 3d hsbs - 720p.mkv");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.Equal(Video3DFormat.HalfSideBySide, ((Video)Assert.Single(result!.Items)).Video3DFormat);
    }

    [Fact]
    public void Season_SidecarsDoNotPairOrBlockAPair()
    {
        // "Show S01E01.nfo" must not make the stem ambiguous, and a subtitle is never a version.
        EnableShows();
        var files = Files("Show S01E01.mkv", "Show S01E01.nfo", "Show S01E01 - 720p.mp4", "Show S01E01 - 720p.srt");

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var episode = (Video)Assert.Single(result!.Items);
        Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E01 - 720p.mp4") }, episode.LocalAlternateVersions);
        Assert.Contains(result.ExtraFiles, f => f.Name == "Show S01E01.nfo");
        Assert.Contains(result.ExtraFiles, f => f.Name == "Show S01E01 - 720p.srt");
    }

    [Fact]
    public void Season_NothingToMerge_ClaimsNothing()
    {
        EnableShows();
        var files = Files("Show S01E01.mkv", "Show S01E02.mkv");
        Assert.Null(Resolve(files, CollectionType.tvshows));
    }

    [Fact]
    public void Season_OutsideAConfiguredRoot_ClaimsNothing()
    {
        EnableShows("/media/Peliculas");
        var files = Files("Show S01E01.mkv", "Show S01E01 - 720p.mp4");
        Assert.Null(Resolve(files, CollectionType.tvshows));
    }

    [Fact]
    public void Shows_NotOptedIn_ClaimsNothing()
    {
        // A configuration saved before shows were covered: grouping on, no roots. It must keep
        // grouping movie libraries alone after an upgrade.
        Enable();
        var files = Files("Show S01E01.mkv", "Show S01E01 - 720p.mp4");

        Assert.Null(Resolve(files, CollectionType.tvshows));
        Assert.NotNull(Resolve(files, CollectionType.movies));
    }

    [Fact]
    public void Shows_OptedInUnderAConfiguredRoot_Groups()
    {
        EnableShows(_tempDir);
        var files = Files("Show S01E01.mkv", "Show S01E01 - 720p.mp4");

        var episode = (Video)Assert.Single(Resolve(files, CollectionType.tvshows)!.Items);
        Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E01 - 720p.mp4") }, episode.LocalAlternateVersions);
    }

    [Fact]
    public void Shows_OptInAloneDoesNothingWithGroupingOff()
    {
        EnableShows();
        _plugin.Configuration.EnableVersionGrouping = false;
        var files = Files("Show S01E01.mkv", "Show S01E01 - 720p.mp4");

        Assert.Null(Resolve(files, CollectionType.tvshows));
    }

    [Fact]
    public void Season_StackedOriginalWithPerPartCopies_IsLeftToJellyfin()
    {
        // Jellyfin keeps a stacked alternate through its first part and finds the rest by the
        // stack naming rule, which these copy names do not match. Two copy paths would become two
        // half alternates of one episode, so the folder is not claimed.
        EnableShows();
        var files = Files(
            "Show S01E01 - part1.mkv",
            "Show S01E01 - part2.mkv",
            "Show S01E01 - part1 - 720p.mkv",
            "Show S01E01 - part2 - 720p.mkv");

        Assert.Null(Resolve(files, CollectionType.tvshows));
    }

    [Fact]
    public void Season_StackedOriginalWithOneCopy_IsLeftToJellyfin()
    {
        // A copy of one part only would make a version that stops halfway.
        EnableShows();
        var files = Files("Show S01E01 - part1.mkv", "Show S01E01 - part2.mkv", "Show S01E01 - part1 - 720p.mkv");

        Assert.Null(Resolve(files, CollectionType.tvshows));
    }

    [Fact]
    public void Season_AStackedEpisodeDoesNotStopItsNeighboursGrouping()
    {
        EnableShows();
        var names = new[]
        {
            "Show S01E01 - part1.mkv",
            "Show S01E01 - part2.mkv",
            "Show S01E01 - part1 - 720p.mkv",
            "Show S01E01 - part2 - 720p.mkv",
            "Show S01E02.mkv",
            "Show S01E02 - 720p.mkv",
        };
        var files = Files(names);

        var result = Resolve(files, CollectionType.tvshows);

        Assert.NotNull(result);
        var neighbour = (Video)result!.Items.Single(i => i.Path == Path.Combine(_tempDir, "Show S01E02.mkv"));
        Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E02 - 720p.mkv") }, neighbour.LocalAlternateVersions);

        // The plugin adds nothing to the stacked episode: whatever it carries is Jellyfin's own
        // grouping of those four files. Jellyfin 12 lists each copy part as an alternate there
        // itself; that is upstream behaviour, and the plugin neither adds to it nor changes it.
        var stacked = (Video)result.Items.Single(i => i.Path == Path.Combine(_tempDir, "Show S01E01 - part1.mkv"));
        Assert.Equal(new[] { Path.Combine(_tempDir, "Show S01E01 - part2.mkv") }, stacked.AdditionalParts);
        var jellyfin = JellyfinGroups(names.Take(4), CollectionType.tvshows)
            .Single(g => g.Files[0].Path == stacked.Path);
        Assert.Equal(jellyfin.AlternateVersions.Select(v => v.Files[0].Path), stacked.LocalAlternateVersions);

        // And no file is lost.
        var seen = result.Items.SelectMany(i =>
                new[] { i.Path }
                    .Concat(((Video)i).LocalAlternateVersions)
                    .Concat(((Video)i).AdditionalParts))
            .Concat(result.ExtraFiles.Select(f => f.FullName))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in names)
        {
            Assert.Contains(Path.Combine(_tempDir, name), seen);
        }
    }

    [Fact]
    public void Season_NoPairByName_ClaimsNothingWithoutResolving()
    {
        // With no video extensions known, resolving any file throws, and the throw is logged as a
        // failure. A folder with no pair by name must decline before resolving anything.
        EnableShows();
        var logger = new RecordingLogger();
        var broken = new NamingOptions { VideoFileExtensions = null! };
        var resolver = new VersionGroupingResolver(broken, new VideoListResolver(broken), logger);

        var none = Files("Show S01E01.mkv", "Show S01E02.mkv", "Show S01E03.mkv");
        Assert.Null(resolver.ResolveMultiple(Parent(), none, CollectionType.tvshows, Mock.Of<IDirectoryService>()));
        Assert.Equal(0, logger.Errors);

        // Positive control: a folder that does hold a pair resolves, and so reaches the throw.
        var paired = Files("Show S01E04.mkv", "Show S01E04 - 720p.mkv");
        Assert.Null(resolver.ResolveMultiple(Parent(), paired, CollectionType.tvshows, Mock.Of<IDirectoryService>()));
        Assert.Equal(1, logger.Errors);
    }

    [Fact]
    public void Movies_NoPairByName_ClaimsNothingWithoutResolving()
    {
        Enable();
        var logger = new RecordingLogger();
        var broken = new NamingOptions { VideoFileExtensions = null! };
        var resolver = new VersionGroupingResolver(broken, new VideoListResolver(broken), logger);

        var none = Files("Alien (1979).mkv", "Aliens (1986).mkv");
        Assert.Null(resolver.ResolveMultiple(Parent(), none, CollectionType.movies, Mock.Of<IDirectoryService>()));
        Assert.Equal(0, logger.Errors);

        var paired = Files("Heat (1995).mkv", "Heat (1995) - 720p.mkv");
        Assert.Null(resolver.ResolveMultiple(Parent(), paired, CollectionType.movies, Mock.Of<IDirectoryService>()));
        Assert.Equal(1, logger.Errors);
    }

    [Fact]
    public void Movies_StackedFilmWithPerPartCopies_IsNotMergedButOthersAre()
    {
        Enable();
        var files = Files(
            "Film (2000) - part1.mkv",
            "Film (2000) - part2.mkv",
            "Film (2000) - part1 - 720p.mkv",
            "Film (2000) - part2 - 720p.mkv",
            "Other (2001).mkv",
            "Other (2001) - 720p.mkv");

        var result = Resolve(files);

        Assert.NotNull(result);
        var other = (Video)result!.Items.Single(i => i.Path == Path.Combine(_tempDir, "Other (2001).mkv"));
        Assert.Equal(new[] { Path.Combine(_tempDir, "Other (2001) - 720p.mkv") }, other.LocalAlternateVersions);
        var film = (Video)result.Items.Single(i => i.Path == Path.Combine(_tempDir, "Film (2000) - part1.mkv"));
        Assert.Equal(new[] { Path.Combine(_tempDir, "Film (2000) - part2.mkv") }, film.AdditionalParts);
        Assert.Empty(film.LocalAlternateVersions);
        Assert.Contains(result.Items, i => i.Path == Path.Combine(_tempDir, "Film (2000) - part1 - 720p.mkv"));
        Assert.Contains(result.Items, i => i.Path == Path.Combine(_tempDir, "Film (2000) - part2 - 720p.mkv"));
    }

    [Fact]
    public void Movies_StackedFilmWithPerPartCopiesAlone_ClaimsNothing()
    {
        Enable();
        var files = Files(
            "Film (2000) - part1.mkv",
            "Film (2000) - part2.mkv",
            "Film (2000) - part1 - 720p.mkv",
            "Film (2000) - part2 - 720p.mkv");

        Assert.Null(Resolve(files));
    }

    private List<VideoInfo> JellyfinGroups(IEnumerable<string> names, CollectionType type)
    {
        var options = new NamingOptions();
        var infos = names
            .Select(n => VideoResolver.Resolve(Path.Combine(_tempDir, n), false, options, true, _tempDir))
            .OfType<VideoFileInfo>()
            .ToList();
        return new VideoListResolver(options).Resolve(infos, true, true, _tempDir, type).ToList();
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger<VersionGroupingResolver>
    {
        public int Errors { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Error)
            {
                Errors++;
            }
        }
    }

    [Fact]
    public void OutsideAConfiguredRoot_ClaimsNothing()
    {
        Enable("/some/other/library");
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");
        Assert.Null(Resolve(files));
    }

    [Fact]
    public void NoSuffixesConfigured_PairsWithTheDefaultSuffix()
    {
        // An empty list is what a config that never set suffixes loads as, and a restarted
        // server has always paired " - 720p" copies for it.
        Enable();
        _plugin.Configuration.VersionGroupingSuffixes = new List<string>();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");
        var result = Resolve(files);
        Assert.NotNull(result);
        var movie = Assert.Single(result!.Items);
        Assert.Equal(Path.Combine(_tempDir, "Alien (1979).mkv"), movie.Path);
        var version = Assert.Single(((Video)movie).LocalAlternateVersions);
        Assert.Equal(Path.Combine(_tempDir, "Alien (1979) - 720p.mkv"), version);
    }

    [Fact]
    public void NothingToMerge_ClaimsNothing()
    {
        // Declining leaves stacking, extras and naming entirely to Jellyfin.
        Enable();
        var files = Files("Alien (1979).mkv", "Aliens (1986).mkv");
        Assert.Null(Resolve(files));
    }

    [Fact]
    public void DiscImage_IsLeftToJellyfinWithoutBlockingOtherPairs()
    {
        // VideoType and IsoType need the file inspected, so only the .iso goes to ExtraFiles;
        // sibling pairs in the same flat folder still group.
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv", "Blade Runner (1982).iso");

        var result = Resolve(files);

        Assert.NotNull(result);
        var movie = Assert.Single(result!.Items);
        Assert.Equal(Path.Combine(_tempDir, "Alien (1979).mkv"), movie.Path);
        Assert.Equal(new[] { Path.Combine(_tempDir, "Alien (1979) - 720p.mkv") }, ((Video)movie).LocalAlternateVersions);
        Assert.True(((Video)movie).IsInMixedFolder);
        var extra = Assert.Single(result.ExtraFiles);
        Assert.Equal("Blade Runner (1982).iso", extra.Name);
    }

    [Fact]
    public void DiscImage_AloneWithCopy_ClaimsNothing()
    {
        Enable();
        var files = Files("Alien (1979).iso", "Alien (1979) - 720p.mkv");
        Assert.Null(Resolve(files));
    }

    [Fact]
    public void StubFile_IsLeftToJellyfinOnceWithoutBlockingOtherPairs()
    {
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv", "Blade Runner (1982).dvd.disc");

        var result = Resolve(files);

        Assert.NotNull(result);
        var movie = Assert.Single(result!.Items);
        Assert.Equal(Path.Combine(_tempDir, "Alien (1979).mkv"), movie.Path);
        Assert.True(((Video)movie).IsInMixedFolder);
        var extra = Assert.Single(result.ExtraFiles);
        Assert.Equal("Blade Runner (1982).dvd.disc", extra.Name);
    }

    [Fact]
    public void StubFile_AloneWithCopy_ClaimsNothing()
    {
        Enable();
        var files = Files("Alien (1979).dvd.disc", "Alien (1979) - 720p.mkv");
        Assert.Null(Resolve(files));
    }

    [Fact]
    public void Movie_Sidecar_IsPreservedInExtraFiles()
    {
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv", "Alien (1979).nfo");

        var result = Resolve(files);

        Assert.NotNull(result);
        var movie = Assert.Single(result!.Items);
        Assert.Equal(Path.Combine(_tempDir, "Alien (1979).mkv"), movie.Path);
        Assert.Equal(new[] { Path.Combine(_tempDir, "Alien (1979) - 720p.mkv") }, ((Video)movie).LocalAlternateVersions);
        var extra = Assert.Single(result.ExtraFiles);
        Assert.Equal("Alien (1979).nfo", extra.Name);
    }

    [Fact]
    public void SiblingCopy_BecomesAnAlternateVersionOfTheOriginal()
    {
        Enable(_tempDir);
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");

        var result = Resolve(files);

        Assert.NotNull(result);
        var movie = Assert.Single(result!.Items);
        Assert.Equal(Path.Combine(_tempDir, "Alien (1979).mkv"), movie.Path);
        var version = Assert.Single(((Video)movie).LocalAlternateVersions);
        Assert.Equal(Path.Combine(_tempDir, "Alien (1979) - 720p.mkv"), version);
        Assert.Equal(1979, movie.ProductionYear);
        Assert.Empty(result.ExtraFiles);
    }

    [Fact]
    public void OtherFilmsInTheFolder_SurviveAsTheirOwnItems()
    {
        Enable();
        var files = Files(
            "Alien (1979).mkv",
            "Alien (1979) - 720p.mkv",
            "Aliens (1986).mkv",
            "Blade Runner (1982).mkv");

        var result = Resolve(files);

        Assert.NotNull(result);
        Assert.Equal(3, result!.Items.Count);
        Assert.DoesNotContain(result.Items, i => i.Path.Contains(" - 720p", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryFileIsAccountedFor_NoneSilentlyDropped()
    {
        // A file that is neither an item nor an extra would simply vanish from the library.
        Enable();
        var names = new[] { "Alien (1979).mkv", "Alien (1979) - 720p.mkv", "Aliens (1986).mkv" };
        var files = Files(names);

        var result = Resolve(files);

        Assert.NotNull(result);
        var seen = result!.Items.SelectMany(i =>
                new[] { i.Path }
                    .Concat(((Video)i).LocalAlternateVersions)
                    .Concat(((Video)i).AdditionalParts))
            .Concat(result.ExtraFiles.Select(f => f.FullName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            Assert.Contains(Path.Combine(_tempDir, name), seen);
        }
    }

    [Fact]
    public void CopyInADifferentContainer_StillGroups()
    {
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mp4");

        var result = Resolve(files);

        Assert.NotNull(result);
        var movie = Assert.Single(result!.Items);
        Assert.EndsWith(".mkv", movie.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void LanguageSibling_IsNotSwallowed()
    {
        // Jellyfin's own folder-name rule would merge this one; ours must not.
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - German.mkv");

        Assert.Null(Resolve(files));
    }

    [Fact]
    public void AMalformedEntry_DoesNotBreakTheScan()
    {
        // A throw during resolution would abort the library scan, so it has to degrade to "not mine".
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");
        files.Add(new FileSystemMetadata { FullName = null!, Name = null!, IsDirectory = false });

        Assert.Null(Resolve(files));
    }

    [Fact]
    public void OnlyOneRealFileAmongTheEntries_ClaimsNothing()
    {
        Enable();
        var files = Files("Alien (1979).mkv");
        var sub = Path.Combine(_tempDir, "Some Folder");
        Directory.CreateDirectory(sub);
        files.Add(new FileSystemMetadata { FullName = sub, Name = "Some Folder", IsDirectory = true });

        Assert.Null(Resolve(files));
    }

    [Fact]
    public void SampleFiles_AreNotFilms()
    {
        // Jellyfin's own movie resolver drops these before resolving; so must this.
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv", "Alien (1979)-sample.mkv");

        var result = Resolve(files);

        Assert.NotNull(result);
        Assert.Single(result!.Items);
        Assert.DoesNotContain(result.Items, i => i.Path.Contains("sample", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NoConfiguredRoots_MeansEveryMovieLibrary()
    {
        Enable();
        _plugin.Configuration.VersionGroupingRoots = null!;
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");

        Assert.NotNull(Resolve(files));
    }

    [Fact]
    public void ARootWithATrailingSlash_StillMatches()
    {
        Enable(_tempDir + Path.DirectorySeparatorChar);
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");

        Assert.NotNull(Resolve(files));
    }

    [Fact]
    public void ASiblingDirectoryWithASharedPrefix_IsNotInsideTheRoot()
    {
        // "/media/Pel" must not swallow "/media/Peliculas".
        Enable(_tempDir + "-other");
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");

        Assert.Null(Resolve(files));
    }

    [Theory]
    [InlineData("hsbs", Video3DFormat.HalfSideBySide)]
    [InlineData("sbs", Video3DFormat.HalfSideBySide)]
    [InlineData("sbs3d", Video3DFormat.HalfSideBySide)]
    [InlineData("fsbs", Video3DFormat.FullSideBySide)]
    [InlineData("htab", Video3DFormat.HalfTopAndBottom)]
    [InlineData("tab", Video3DFormat.HalfTopAndBottom)]
    [InlineData("ftab", Video3DFormat.FullTopAndBottom)]
    [InlineData("mvc", Video3DFormat.MVC)]
    public void ThreeDFormat_IsCarriedOntoTheGroupedFilm(string token, Video3DFormat expected)
    {
        Enable();
        var files = Files(
            "Alien (1979) 3d " + token + ".mkv",
            "Alien (1979) 3d " + token + " - 720p.mkv");

        var result = Resolve(files);

        Assert.NotNull(result);
        var movie = Assert.Single(result!.Items);
        Assert.Equal(expected, ((Video)movie).Video3DFormat);
    }

    [Fact]
    public void AFilmWithNo3DMarking_HasNo3DFormat()
    {
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");

        var result = Resolve(files);

        Assert.Null(((Video)Assert.Single(result!.Items)).Video3DFormat);
    }

    [Fact]
    public void ATrailerBesideTheFilm_IsAnExtraNotAFilm()
    {
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv", "Alien (1979)-trailer.mkv");

        var result = Resolve(files);

        Assert.NotNull(result);
        Assert.Single(result!.Items);
        Assert.Contains(result.ExtraFiles, f => f.Name.Contains("trailer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Directories_ArePassedThroughForNormalResolution()
    {
        Enable();
        var files = Files("Alien (1979).mkv", "Alien (1979) - 720p.mkv");
        var sub = Path.Combine(_tempDir, "Blade Runner (1982)");
        Directory.CreateDirectory(sub);
        files.Add(new FileSystemMetadata { FullName = sub, Name = "Blade Runner (1982)", IsDirectory = true });

        var result = Resolve(files);

        Assert.NotNull(result);
        Assert.Single(result!.Items);
        Assert.Contains(result.ExtraFiles, f => f.FullName == sub);
    }
}
