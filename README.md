# Chat 2.1

A performance-tuned fork of [Chat 2](https://github.com/Infiziert90/ChatTwo) for FFXIV.

Replaces the in-game chat window with unlimited tabs, pop-out windows, custom fonts, RGB channel colors, emotes, and screenshot mode, with major performance improvements and automatic Chat 2 settings and history import.

## What's improved

- **Faster rendering and scrolling:** Virtualized chat rendering with cached row heights, cached text encoding, and minimal per-frame work even in busy raids or large logs.
- **Lower memory and CPU use:** Lazy-loaded paged history that loads older messages as you scroll up and trims back when you return to the bottom, plus batched database writes and zero idle polling.
- **Quality of life:** Collapsible CWLS and LS 1-8 sidebar groups with unread highlights, date dividers, Jump to latest button, and automatic one-click import from Chat 2.

## Install

Add this in `/xlsettings` > **Experimental** > **Custom Plugin Repositories**, then install **Chat 2.1** from `/xlplugins`:

```text
https://raw.githubusercontent.com/arikirino/Chat-2.1/main/repo.json
```

`/chat2` opens settings. If you already used Chat 2, your settings and chat database import automatically on first launch (or anytime from **Database** settings).

## Build from source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Dalamud API 15. Run `build.bat`, then point Dalamud's **Dev Plugin Locations** to `ChatTwo\bin\Release\Chat21.dll`.

## IPC Integration

Other plugins can hook into Chat 2.1's context menu. See the [IPC Guide](ipc.md).

## Credits

Forked from [Chat 2](https://github.com/Infiziert90/ChatTwo) by Infi and Anna.
