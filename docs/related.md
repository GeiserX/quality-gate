---
title: "Companion Jellyfin plugins, encoder, and related tools"
description: "Explore companion Jellyfin tools by GeiserX: quality-gate-encoder for pre-encoding, smart-covers, whisper-subs, and jellyfin-telegram-channel-sync."
---

# Related projects

The other Jellyfin projects in the same family. Each one works on its own; Quality Gate only
needs [quality-gate-encoder](https://github.com/GeiserX/quality-gate-encoder) when you want
[encode priority](encode-priority.md).

- [quality-gate-encoder](https://github.com/GeiserX/quality-gate-encoder) (formerly jellyfin-encoder) does automatic 720p HEVC, H.264 or AV1 transcoding, with optional symlinks for multi-version support. It is the encoder [One library, two qualities](one-library.md) and [Encode priority](encode-priority.md) are written for.
- [smart-covers](https://github.com/GeiserX/smart-covers) provides cover extraction for books, audiobooks, comics, magazines and music libraries, with online fallback.
- [whisper-subs](https://github.com/GeiserX/whisper-subs) generates subtitles locally using Whisper.
- [jellyfin-telegram-channel-sync](https://github.com/GeiserX/jellyfin-telegram-channel-sync) syncs Jellyfin access with Telegram channel membership.
