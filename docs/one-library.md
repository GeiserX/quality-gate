---
title: "Group encoded copies with originals in one Jellyfin library"
description: "Show Film.mkv and Film - 720p.mkv as one item in Jellyfin movies or shows libraries using exact suffix matching, path roots, and best-first ordering."
---

# One library, two qualities

How to keep a smaller encode beside each original and have Jellyfin show them as one film with
two versions, instead of two films. The encodes can come from any encoder;
[quality-gate-encoder](https://github.com/GeiserX/quality-gate-encoder) makes them with the
default ` - 720p` suffix.

This is the feature that takes the longest to get right, so this page is long. The rules are
strict on purpose: a resolver that guesses would re-identify your library differently on every
scan.

## The problem it solves

Jellyfin does merge alternate versions, but only inside a folder named after the film. Its rule
keys grouping to the containing folder's name and requires every file to start with it. So this
works out of the box:

```text
Films/
  Blade Runner (1982)/
    Blade Runner (1982).mkv
    Blade Runner (1982) - 720p.mp4
```

and this does not:

```text
Films/
  Blade Runner (1982).mkv
  Blade Runner (1982) - 720p.mp4      <- shows up as a second film
```

The obvious workaround does not hold. Merging the two by hand through
`POST /Videos/MergeVersions` writes a linked alternate, and the next library scan re-resolves
the file as standalone and throws the link away. Grouping only lasts if it is rebuilt at resolve
time, which is what this resolver does. It runs on every scan, so it persists.

## Turning it on

In **Dashboard, Plugins, QualityGate**, under **Version Grouping**:

1. Tick **Group an encoded copy with its original**.
2. For shows libraries as well, tick **Also group episode copies in shows libraries**. It is off
   by default, so grouping covers movie libraries alone until you tick it.
3. Optionally list **library paths**, one per line. Leave empty to apply to every movie library,
   and to every shows library when episode grouping is on.
4. Set the **suffixes** that mark an encoded copy, one per line. Leave the box empty to use the
   default, ` - 720p`, including the leading space and hyphen.
5. Save, then run a library scan.

It is off by default because it changes how a library resolves, which should be a deliberate
choice rather than something that happens on upgrade.

## The naming rule

A file is an encoded copy of another when its name, without the extension, is **exactly** the
other file's name plus one of your configured suffixes.

That is the whole rule. It never looks at probe data, so the same files always pair the same
way, scan after scan.

With the default suffix ` - 720p`:

| Files in the folder | Result |
|---|---|
| `Film.mkv` + `Film - 720p.mp4` | Pairs. `Film.mkv` is the original |
| `Film (1982).mkv` + `Film (1982) - 720p.mp4` | Pairs |
| `Film.mkv` + `Film - German.mkv` | Does not pair. `- German` is not a configured suffix |
| `Film.mkv` + `Film-720p.mp4` | Does not pair. The suffix is ` - 720p`, with spaces |
| `Film - 720p.mp4` alone | Does not pair. There is no original to attach to |
| ` - 720p.mkv` | Never pairs. A file named only the suffix is not an encode of an empty name |
| `Film.mkv` + `Film.mp4` + `Film - 720p.mkv` | Pairs nothing. Two files claim the stem `Film`, which is ambiguous |

Extensions are irrelevant to pairing, and the two files do not need to share one. The original
is always the file **without** the suffix.

Three sharp edges in the suffix list:

- **Suffixes are not trimmed.** The list is split on newlines and blank lines are dropped, but
  leading and trailing spaces are kept, which is what makes the default ` - 720p` work. A suffix
  you typed with a stray trailing space will not match.
- **Order matters, because the first matching suffix wins.** With `p` listed before ` - 720p`,
  `Film - 720p` reduces to the stem `Film - 720`, not `Film`, and pairs with nothing. Put the
  longer, more specific suffixes first.
- **The rule is quality-blind.** Nothing checks that the suffixed file is actually smaller. Name
  a 4K file `Film - 720p.mkv` and it becomes the alternate version of `Film.mkv`. The resolution
  cap still measures the real stream height, so a capped user is not served it, but the version
  picker will label it misleadingly.

Jellyfin's own rule is looser and would also swallow `Film - German.mkv` as a version of
`Film.mkv`. This one is deliberately narrower, because a wrongly merged foreign-language cut is
much more annoying to unpick than an unmerged file.

## When the resolver declines

It hands the folder straight back to Jellyfin's normal resolvers, changing nothing, when any of
these is true:

- Version grouping is switched off.
- The library is neither a **movies** library nor a **shows** library with episode grouping on.
- The folder is not under one of your configured paths.
- The folder holds fewer than two files.
- After ignoring samples and leaving `.iso`, `.img`, `.strm` and stub files (`.disc`) to
  Jellyfin, fewer than two candidate files remain. Jellyfin inspects disc images and stubs to set
  `VideoType` and `IsoType`, so those individual files are never paired and are handed back as
  extras while other pairs in the same folder still group.
- **No actual pair was found.** The names are checked first, before anything is resolved, so a
  folder whose file names cannot pair costs a string comparison and nothing more. Names that
  could pair but turn out not to be two videos (a `- 720p.srt` beside its episode) are resolved
  once and then left to Jellyfin.

A pair whose original or copy is one part of a stack, such as `Film - part1.mkv`, is never
merged. Jellyfin keeps a stacked version as an alternate through its first part, then finds the
other parts again by its stack naming rule. That rule wants the part number at the end of the
name, so the copies `Film - part1 - 720p.mkv` and `Film - part2 - 720p.mkv` never form a stack,
and there is no correct way to list them as one version. Those files are left to Jellyfin. The
other pairs in the same folder still group.

The no-pair rule matters most. The resolver claims a folder only when there is a real pair to
merge. A folder of unrelated films is untouched, and everything Jellyfin normally does with it,
naming, stacking, extras detection, still happens.

Files matching `sample` as a whole word, case-insensitively, are ignored, which mirrors
Jellyfin's own movie resolver. When this resolver claims a folder, those sample files are dropped
from its result entirely rather than passed back as extras. Subdirectories are left alone and
recursed into as usual.

Switching the feature back off re-splits the groups on the next scan.

## Path matching

A folder is under a configured root when its path equals the root, or begins with the root
followed by a separator. `/media/Films` covers `/media/Films` and `/media/Films/Kids`, and does
not cover `/media/Films2`. Trailing slashes are trimmed and both separator characters are
accepted. Matching is case-sensitive except on Windows.

Use the path Jellyfin sees. Inside Docker that is the container path, `/media/Films`, not the
host path.

## Television

Jellyfin groups the versions of an episode by the season and episode number it parses from each
file name. That fails in two ways, and the resolver fixes both in shows libraries:

- **The original's name has no number Jellyfin trusts.** `T7/09 Title.mkv` gives no key, so
  `09 Title - 720p.mp4` stays an episode of its own, and Jellyfin often reads the `720` of the
  suffix as its episode number.
- **Only the copy names a resolution.** When both files do get the same key, Jellyfin puts the
  name with a resolution in it first. `Show S01E01 - Title - 720p.mkv` becomes the episode and
  `Show S01E01 - Title.mkv` its alternate version.

Here the copies are paired by the same exact-name rule as films and taken out before Jellyfin
sees the folder. Jellyfin resolves the originals exactly as it would without the plugin, and each
copy then joins the episode its original ended up in, as an alternate version. The original
stays the primary. A copy whose original is missing is left to Jellyfin.

Episode grouping has its own switch, **Also group episode copies in shows libraries**
(`EnableTvVersionGrouping`), off by default. Up to 3.9, grouping covered movie libraries alone,
and 3.10.0.0 extended an existing setup to shows libraries without asking. From 3.10.1.0 a shows
library is grouped only when that switch is on, and only under the listed library paths if there
are any.

Some limits:

- **The copy must sit beside its original.** A copy in another folder, or in a separate output
  directory, is not in the same listing, so it is not grouped. Jellyfin resolves it as usual.
- **Stacked episodes are left to Jellyfin.** See [when the resolver declines](#when-the-resolver-declines).
  For `Show S01E01 - part1.mkv` and `- part2.mkv` with per-part copies, Jellyfin 12's own
  episode grouping lists each copy part as a separate alternate version. That happens without
  the plugin too, and the plugin does not change it.
- **Season and episode numbers come from Jellyfin's metadata refresh.** The resolver sets the
  episode's path, name, parts and versions. The season and episode numbers, and the series and
  season it belongs to, are filled in by Jellyfin's normal metadata refresh from the path. Jellyfin
  does the same for every episode it resolves from a folder listing. A name Jellyfin cannot parse
  a number from still has no number after grouping. The copy joins the right episode, but grouping
  cannot invent the number.

When a scan swaps the primary of an existing episode (the second case), Jellyfin keeps the copy
as an alternate version of the original. Watch state recorded against the copy stays on the
copy's own item, so migrate it to the original if viewers have been playing the copies.

## Which version plays

The original, the file without the suffix, becomes the item itself. Its path is the item's path,
and the encoded copy is attached as an alternate version. Both appear in the version picker.

Which one a client actually plays is a separate question, decided later. Clients play the first
entry in the media source list, and Jellyfin's own ordering promotes whichever filename carries a
resolution token, so an untouched list hands the viewer the ` - 720p` encode ahead of the
original. QualityGate reorders that list best-first at the API layer, which is what makes the
original play by default. Grouping decides identity; ordering decides playback. You need both.

For a user under a resolution cap, that choice is made again at playback: QualityGate offers the
version within their cap and refuses the original. See [how it works](how-it-works.md) for the
detail. The two features are independent, and either works without the other.

## Before you switch it on

**Grouping changes item identity, and watch history follows identity.** Jellyfin derives an
item's id from its type and path. Folding a standalone item into a version group removes the
separate item that the encoded copy used to be, and any watch state recorded against that
separate item goes with it. History on the original is unaffected, because its path does not
change.

In practice this matters if people have been watching the encoded copies as if they were their
own films. If that is your situation, migrate the play state first, or accept the loss
deliberately.

The same applies on upgrade when grouping is already switched on and a folder previously held back
by an `.iso`, `.img`, `.strm` or stub file begins grouping on the first scan after updating:
migrate play state from any standalone copies in that folder before scanning, or accept the loss.
Switching grouping back off restores separate catalog entries, but does not guarantee recovery of
prior watch state.

Try it on a copy or a small test library before a library of thousands. The resolver is
conservative and declines rather than guessing, but a library scan is a poor place to discover
you meant a different suffix.

## Checking that it worked

After the scan, open a film that has an encode beside it. It should appear once, and the version
picker should offer two entries.

If it still appears twice, work through this in order:

1. Is the plugin **Active**? An unloaded plugin resolves nothing. See
   [troubleshooting](troubleshooting.md#the-plugin-vanished-after-an-update).
2. Is `EnableVersionGrouping` actually true in the live config? Check with the API call in
   [configuration](configuration.md#checking-the-live-configuration), not the admin page.
3. Is the library type **Movies**? For a **Shows** library, is `EnableTvVersionGrouping` true as well?
4. Does the folder path sit under one of your configured roots, using the path Jellyfin sees?
5. Do the two filenames differ by *exactly* one configured suffix? A double space or a missing
   hyphen is enough to stop the pairing.
6. Did you run a full scan after saving? The grouping is built at resolve time.

A renamed file does not repair a group that has already formed the wrong way. Rename first, then
rescan.

## Companion: quality-gate-encoder

A cap only helps a viewer if a version within it exists. Without one, Jellyfin transcodes live.
[quality-gate-encoder](https://github.com/GeiserX/quality-gate-encoder) (Docker image
[`drumsergio/quality-gate-encoder`](https://hub.docker.com/r/drumsergio/quality-gate-encoder),
formerly jellyfin-encoder) pre-encodes a library into 720p versions such as `Film - 720p.mkv`.
Quality Gate then serves those to capped users instead of a live transcode, and version grouping
(this page) shows each one beside its original.
[Encode priority](encode-priority.md) lets the plugin tell the encoder which files to make
first: the ones capped viewers are about to watch.
