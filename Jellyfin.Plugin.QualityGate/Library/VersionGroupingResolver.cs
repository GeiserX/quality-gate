using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Emby.Naming.Common;
using Emby.Naming.Video;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.QualityGate.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QualityGate.Library;

/// <summary>
/// Groups an encoded copy with the original it was made from, wherever the two sit side by side.
/// </summary>
/// <remarks>
/// Jellyfin only merges alternate versions inside a folder named after the film, because its own
/// rule keys grouping to the containing folder's name and demands every file start with it
/// (<c>VideoListResolver.GetVideosGroupedByVersion</c>). A library whose films sit loose at the
/// root therefore cannot carry a second version as a sibling: the copy resolves as a separate
/// film. Merging the two through <c>POST /Videos/MergeVersions</c> does not survive, because that
/// writes a linked alternate while the next scan re-resolves the file as standalone again.
/// Grouping only lasts when it is re-made at resolve time, which is what this does.
///
/// The claim is deliberately conservative. The folder is left entirely to the default resolvers
/// unless there is at least one real pair to merge, and Jellyfin's own naming, stacking and extra
/// detection still do all the work — this only folds the pairs together afterwards.
/// </remarks>
public partial class VersionGroupingResolver : IItemResolver, IMultiItemResolver
{
    /// <summary>The suffix used when the admin has saved none: what quality-gate-encoder names its copies.</summary>
    public const string DefaultSuffix = " - 720p";

    private static readonly IReadOnlyList<string> DefaultSuffixes = new[] { DefaultSuffix };

    /// <summary>Mirrors MovieResolver's own sample exclusion, so the same files are ignored.</summary>
    [GeneratedRegex(@"\bsample\b", RegexOptions.IgnoreCase)]
    private static partial Regex IsSampleRegex();

    private readonly NamingOptions _namingOptions;
    private readonly VideoListResolver _videoListResolver;
    private readonly ILogger<VersionGroupingResolver> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="VersionGroupingResolver"/> class.
    /// </summary>
    /// <param name="namingOptions">Jellyfin's naming options.</param>
    /// <param name="videoListResolver">Jellyfin's own video list resolver.</param>
    /// <param name="logger">Logger.</param>
    public VersionGroupingResolver(
        NamingOptions namingOptions,
        VideoListResolver videoListResolver,
        ILogger<VersionGroupingResolver> logger)
    {
        // Nothing here may throw: the host fails the whole plugin if a part cannot be constructed.
        _namingOptions = namingOptions;
        _videoListResolver = videoListResolver;
        _logger = logger;
    }

    /// <inheritdoc />
    public ResolverPriority Priority => ResolverPriority.Plugin;

    /// <inheritdoc />
    /// <remarks>Single files are never claimed; grouping is only meaningful across a listing.</remarks>
    public BaseItem? ResolvePath(ItemResolveArgs args) => null;

    /// <inheritdoc />
    /// <remarks>
    /// Returns null to decline the folder. The interface is annotated non-nullable, but
    /// LibraryManager.ResolvePaths tests the result with <c>result?.Items.Count > 0</c> and
    /// Jellyfin's own MovieResolver declines the same way, so declining is the supported contract.
    /// </remarks>
    public MultiItemResolverResult ResolveMultiple(
        Folder parent,
        List<FileSystemMetadata> files,
        CollectionType? collectionType,
        IDirectoryService directoryService)
    {
        try
        {
            return Group(parent, files, collectionType)!;
        }
        catch (Exception ex)
        {
            // A throw here would break the library scan itself, so failure means "not mine".
            _logger.LogError(ex, "Version grouping failed for {Path}; leaving it to the default resolvers", parent?.Path);
            return null!;
        }
    }

    private static bool IsUnderConfiguredRoot(string? path, IReadOnlyList<string>? roots)
    {
        // No configured root means every library of an enabled kind, which is what a global toggle should do.
        if (roots is null || roots.Count == 0)
        {
            return true;
        }

        for (var i = 0; i < roots.Count; i++)
        {
            if (PathRoots.IsUnder(path, roots[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Files whose real type cannot be told from the name alone — disc images, stubs, shortcuts.
    /// Jellyfin inspects these to set VideoType and IsoType, so each one is left to the default
    /// resolvers without blocking other pairs in the same folder.
    /// </summary>
    private static bool IsUnsupported(string name)
    {
        var extension = Path.GetExtension(name.AsSpan());
        return extension.Equals(".iso", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".img", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".strm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets the suffixes that mark an encoded copy, with the default applied when none are saved.
    /// </summary>
    /// <remarks>
    /// The default lives here rather than in the list's initialiser. <c>XmlSerializer</c> adds
    /// loaded items to whatever the initialiser put there, so a default in the list gained a
    /// copy on every save and restart, and a list the admin cleared came back.
    /// </remarks>
    /// <param name="config">The plugin configuration.</param>
    /// <returns>The saved suffixes, or <see cref="DefaultSuffix"/> when the list is empty.</returns>
    internal static IReadOnlyList<string> EffectiveSuffixes(PluginConfiguration config)
        => config.VersionGroupingSuffixes is { Count: > 0 } saved ? saved : DefaultSuffixes;

    private MultiItemResolverResult? Group(
        Folder parent,
        List<FileSystemMetadata> files,
        CollectionType? collectionType)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null
            || !config.EnableVersionGrouping
            || !IsEnabledFor(collectionType, config)
            || parent is null
            || files is null
            || files.Count < 2
            || !IsUnderConfiguredRoot(parent.Path, config.VersionGroupingRoots))
        {
            return null;
        }

        var suffixes = EffectiveSuffixes(config);

        var candidates = new List<FileSystemMetadata>();
        var leftOver = new List<FileSystemMetadata>();
        foreach (var child in files)
        {
            if (child.IsDirectory)
            {
                // Directories are recursed into separately, exactly as MovieResolver leaves them.
                leftOver.Add(child);
            }
            else if (IsUnsupported(child.Name))
            {
                // Leave only this file to Jellyfin so one .iso/.img/.strm in a flat library
                // never disables grouping for every other item in the folder.
                leftOver.Add(child);
            }
            else if (!IsSampleRegex().IsMatch(child.Name))
            {
                candidates.Add(child);
            }
        }

        // Most folders hold no copy at all. Settle that on the names before resolving anything,
        // so such a folder is not resolved here and then again by Jellyfin.
        if (candidates.Count < 2
            || !VersionPairing.HasCandidatePair(candidates.Select(c => (string?)c.FullName).ToList(), suffixes))
        {
            return null;
        }

        if (collectionType == CollectionType.tvshows)
        {
            return GroupEpisodes(parent, candidates, leftOver, suffixes, collectionType);
        }

        var videoInfos = new List<VideoFileInfo>();
        var keptCandidates = new List<FileSystemMetadata>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var info = VideoResolver.Resolve(candidate.FullName, candidate.IsDirectory, _namingOptions, true, parent.ContainingFolderPath);
            if (info is null)
            {
                keptCandidates.Add(candidate);
                continue;
            }

            if (info.IsStub)
            {
                leftOver.Add(candidate);
                continue;
            }

            keptCandidates.Add(candidate);
            videoInfos.Add(info);
        }

        candidates = keptCandidates;

        if (videoInfos.Count < 2)
        {
            return null;
        }

        var groups = _videoListResolver.Resolve(videoInfos, true, true, parent.ContainingFolderPath, collectionType);

        // Extras never pair, so they are excluded from the candidate list by holding a null path.
        var groupPaths = groups
            .Select(g => g.ExtraType is null && g.Files.Count > 0 ? g.Files[0].Path : null)
            .ToList();

        var pairs = WithoutStacks(VersionPairing.PairVersions(groupPaths, suffixes), groupPaths, candidates, parent.Path);
        if (pairs.Count == 0)
        {
            // Nothing to merge here, so claim nothing and let Jellyfin resolve the folder as usual.
            return null;
        }

        var alternatesOf = new Dictionary<int, List<int>>();
        foreach (var pair in pairs)
        {
            if (!alternatesOf.TryGetValue(pair.Value, out var list))
            {
                list = new List<int>();
                alternatesOf[pair.Value] = list;
            }

            list.Add(pair.Key);
        }

        var emitted = groups.Count(g => g.ExtraType is null) - pairs.Count;
        var hasLeftOverMedia = leftOver.Any(f => !f.IsDirectory);
        var isInMixedFolder = emitted > 1 || hasLeftOverMedia || parent.IsTopParent;

        var result = new MultiItemResolverResult { ExtraFiles = leftOver };
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < groups.Count; i++)
        {
            var video = groups[i];
            if (video.Files.Count == 0)
            {
                continue;
            }

            foreach (var file in video.Files)
            {
                covered.Add(file.Path);
            }

            if (video.ExtraType is not null)
            {
                var extra = candidates.Find(f => string.Equals(f.FullName, video.Files[0].Path, StringComparison.OrdinalIgnoreCase));
                if (extra is not null)
                {
                    result.ExtraFiles.Add(extra);
                }

                continue;
            }

            if (pairs.ContainsKey(i))
            {
                // Folded into its original below.
                continue;
            }

            var alternates = new List<string>();

            // Anything Jellyfin already grouped stays grouped, then the encoded copies join it.
            foreach (var existing in video.AlternateVersions)
            {
                Take(existing, alternates, covered);
            }

            if (alternatesOf.TryGetValue(i, out var mine))
            {
                foreach (var index in mine)
                {
                    Take(groups[index], alternates, covered);
                }
            }

            var first = video.Files[0];
            var movie = new Movie
            {
                Path = first.Path,
                IsInMixedFolder = isInMixedFolder,
                ProductionYear = video.Year,
                Name = video.Name,
                AdditionalParts = video.Files.Count > 1
                    ? video.Files.Skip(1).Select(f => f.Path).ToArray()
                    : Array.Empty<string>(),
                LocalAlternateVersions = alternates.ToArray()
            };

            Set3DFormat(movie, first);
            result.Items.Add(movie);
        }

        result.ExtraFiles.AddRange(candidates.Where(f => !covered.Contains(f.FullName)));

        _logger.LogInformation(
            "Version grouping merged {Pairs} encoded copies into {Films} films in {Path}",
            pairs.Count,
            result.Items.Count,
            parent.Path);

        return result;
    }

    /// <summary>
    /// Groups the episodes of one folder: each copy joins the original whose name it carries, and
    /// everything else is resolved by Jellyfin exactly as it would be without the plugin.
    /// </summary>
    /// <remarks>
    /// The copies are paired on the raw file names and taken out before Jellyfin sees the folder.
    /// Left in, Jellyfin would either keep a copy as an episode of its own, when the original's name
    /// has no number it trusts, or make the copy the primary version, because a name with a
    /// resolution in it sorts first. A copy whose original does not end up as an episode (an extra,
    /// say) is handed back to the default resolvers unchanged.
    /// </remarks>
    private MultiItemResolverResult? GroupEpisodes(
        Folder parent,
        List<FileSystemMetadata> candidates,
        List<FileSystemMetadata> leftOver,
        IReadOnlyList<string> suffixes,
        CollectionType? collectionType)
    {
        // Only videos pair. A sidecar such as "Episode.nfo" would otherwise make the stem
        // "Episode" ambiguous, and "Episode - 720p.srt" would become a version. Everything that is
        // not a video goes back to the default resolvers untouched.
        var videos = new List<FileSystemMetadata>();
        var videoInfoOf = new Dictionary<FileSystemMetadata, VideoFileInfo>();
        foreach (var candidate in candidates)
        {
            var info = VideoResolver.Resolve(candidate.FullName, candidate.IsDirectory, _namingOptions, true, parent.ContainingFolderPath);
            if (info is null || info.IsStub)
            {
                leftOver.Add(candidate);
                continue;
            }

            videos.Add(candidate);
            videoInfoOf[candidate] = info;
        }

        candidates = videos;
        var paths = candidates.Select(c => (string?)c.FullName).ToList();
        var pairs = WithoutStacks(VersionPairing.PairVersions(paths, suffixes), paths, candidates, parent.Path);
        if (pairs.Count == 0)
        {
            return null;
        }

        var originals = new List<FileSystemMetadata>();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (!pairs.ContainsKey(i))
            {
                originals.Add(candidates[i]);
            }
        }

        var videoInfos = originals.Select(o => videoInfoOf[o]).ToList();

        var groups = _videoListResolver.Resolve(videoInfos, true, true, parent.ContainingFolderPath, collectionType);

        // Which episode each file ended up in, primary or alternate, so a copy can follow its original.
        var groupOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var g = 0; g < groups.Count; g++)
        {
            if (groups[g].ExtraType is not null)
            {
                continue;
            }

            foreach (var file in groups[g].Files)
            {
                groupOf.TryAdd(file.Path, g);
            }

            foreach (var version in groups[g].AlternateVersions)
            {
                foreach (var file in version.Files)
                {
                    groupOf.TryAdd(file.Path, g);
                }
            }
        }

        var copiesOf = new Dictionary<int, List<string>>();
        var result = new MultiItemResolverResult { ExtraFiles = leftOver };
        var merged = 0;
        foreach (var pair in pairs.OrderBy(p => p.Key))
        {
            var copy = candidates[pair.Key];
            if (!groupOf.TryGetValue(candidates[pair.Value].FullName, out var g))
            {
                // The original is not an episode, so the copy is not this plugin's to place.
                result.ExtraFiles.Add(copy);
                continue;
            }

            if (!copiesOf.TryGetValue(g, out var list))
            {
                list = new List<string>();
                copiesOf[g] = list;
            }

            list.Add(copy.FullName);
            merged++;
        }

        if (merged == 0)
        {
            return null;
        }

        var isInMixedFolder = groups.Count > 1 || parent.IsTopParent;
        var covered = new HashSet<string>(StringComparer.Ordinal);

        for (var g = 0; g < groups.Count; g++)
        {
            var video = groups[g];
            if (video.Files.Count == 0)
            {
                continue;
            }

            foreach (var file in video.Files)
            {
                covered.Add(file.Path);
            }

            if (video.ExtraType is not null)
            {
                var extra = originals.Find(f => string.Equals(f.FullName, video.Files[0].Path, StringComparison.Ordinal));
                if (extra is not null)
                {
                    result.ExtraFiles.Add(extra);
                }

                continue;
            }

            var alternates = new List<string>();
            foreach (var existing in video.AlternateVersions)
            {
                Take(existing, alternates, covered);
            }

            if (copiesOf.TryGetValue(g, out var copies))
            {
                alternates.AddRange(copies);
            }

            var first = video.Files[0];
            var episode = new Episode
            {
                Path = first.Path,
                IsInMixedFolder = isInMixedFolder,
                ProductionYear = video.Year,
                Name = video.Name,
                AdditionalParts = video.Files.Count > 1
                    ? video.Files.Skip(1).Select(f => f.Path).ToArray()
                    : Array.Empty<string>(),
                LocalAlternateVersions = alternates.ToArray()
            };

            Set3DFormat(episode, first);
            result.Items.Add(episode);
        }

        result.ExtraFiles.AddRange(originals.Where(f => !covered.Contains(f.FullName)));

        _logger.LogInformation(
            "Version grouping merged {Pairs} encoded copies into {Episodes} episodes in {Path}",
            merged,
            result.Items.Count,
            parent.Path);

        return result;
    }

    /// <summary>
    /// Tells whether grouping is switched on for this kind of library.
    /// </summary>
    /// <remarks>
    /// Shows libraries need their own switch. Grouping covered movie libraries alone up to
    /// 3.9, so a configuration saved then must not start grouping episodes after an upgrade.
    /// </remarks>
    private static bool IsEnabledFor(CollectionType? collectionType, PluginConfiguration config)
        => collectionType switch
        {
            CollectionType.movies => true,
            CollectionType.tvshows => config.EnableTvVersionGrouping,
            _ => false
        };

    /// <summary>
    /// Drops every pair whose original or copy is one part of a stack, such as
    /// <c>Episode - part1.mkv</c>, so Jellyfin resolves those files as it would without the plugin.
    /// </summary>
    /// <remarks>
    /// A stacked version can only be an alternate through its first part: Jellyfin creates one
    /// alternate item per path in <c>LocalAlternateVersions</c> and finds the other parts again
    /// from the stack naming rule. That rule wants the part number at the end of the name, so the
    /// copies <c>Episode - part1 - 720p.mkv</c> and <c>Episode - part2 - 720p.mkv</c> never form a
    /// stack. Listing both would make two half alternates of one episode, and listing one would
    /// leave the other part out. There is no correct way to merge them, so they are not merged.
    /// </remarks>
    private Dictionary<int, int> WithoutStacks(
        IReadOnlyDictionary<int, int> pairs,
        IReadOnlyList<string?> paths,
        IEnumerable<FileSystemMetadata> files,
        string? folder)
    {
        var kept = new Dictionary<int, int>();
        if (pairs.Count == 0)
        {
            return kept;
        }

        var stacked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stack in StackResolver.Resolve(files, _namingOptions))
        {
            foreach (var file in stack.Files)
            {
                stacked.Add(file);
            }
        }

        foreach (var pair in pairs)
        {
            if (stacked.Contains(paths[pair.Key] ?? string.Empty) || stacked.Contains(paths[pair.Value] ?? string.Empty))
            {
                _logger.LogInformation(
                    "Version grouping left {Copy} to Jellyfin in {Path}: the original or the copy is part of a stack",
                    paths[pair.Key],
                    folder);
                continue;
            }

            kept[pair.Key] = pair.Value;
        }

        return kept;
    }

    /// <summary>
    /// Records a version as an alternate and marks every file it spans as accounted for, so no
    /// file is left to be resolved a second time as a film of its own.
    /// </summary>
    private static void Take(VideoInfo version, List<string> alternates, HashSet<string> covered)
    {
        if (version.Files.Count == 0)
        {
            return;
        }

        alternates.Add(version.Files[0].Path);
        foreach (var file in version.Files)
        {
            covered.Add(file.Path);
        }
    }

    /// <summary>
    /// Mirrors BaseVideoResolver.Set3DFormat, which lives in the server assembly a plugin cannot reference.
    /// </summary>
    private static void Set3DFormat(Video video, VideoFileInfo info)
    {
        if (!info.Is3D)
        {
            return;
        }

        video.Video3DFormat = info.Format3D?.ToLowerInvariant() switch
        {
            "fsbs" => Video3DFormat.FullSideBySide,
            "ftab" => Video3DFormat.FullTopAndBottom,
            "hsbs" => Video3DFormat.HalfSideBySide,
            "htab" => Video3DFormat.HalfTopAndBottom,
            "sbs" => Video3DFormat.HalfSideBySide,
            "sbs3d" => Video3DFormat.HalfSideBySide,
            "tab" => Video3DFormat.HalfTopAndBottom,
            "mvc" => Video3DFormat.MVC,
            _ => video.Video3DFormat
        };
    }
}
