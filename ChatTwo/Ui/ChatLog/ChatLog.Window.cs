using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using ChatTwo.Code;
using ChatTwo.GameFunctions;
using ChatTwo.GameFunctions.Types;
using ChatTwo.Resources;
using ChatTwo.Ui.Handler;
using ChatTwo.Util;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface;
using Dalamud.Interface.Style;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.UI;
using Dalamud.Bindings.ImGui;
using Lumina.Extensions;

namespace ChatTwo.Ui.ChatLog;

public partial class ChatLog : Window, IChatWindow
{
    private const string ChatChannelPicker = "chat-channel-picker";

    private readonly Plugin Plugin;
    public readonly InputHandler InputHandler;

    public bool TellSpecial;
    private readonly Stopwatch LastResize = new();

    // Used to detect channel changes for the webinterface
    public Chunk[] PreviousChannel = [];

    private unsafe ImGuiViewport* LastViewport;
    private bool WasDocked;

    private bool DrewThisFrame;

    public bool IsHidden;
    public HideState CurrentHideState { get; set; } = HideState.None;

    public Vector2 LastWindowPos { get; set; } = Vector2.Zero;
    public Vector2 LastWindowSize { get; set; } = Vector2.Zero;

    public readonly List<bool> PopOutDocked = [];
    public readonly HashSet<Guid> PopOutWindows = [];

    public ChatLog(Plugin plugin) : base($"{Plugin.PluginName}###chat2")
    {
        Plugin = plugin;

        Size = new Vector2(500, 250);
        SizeCondition = ImGuiCond.FirstUseEver;

        PositionCondition = ImGuiCond.Always;

        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;

        InputHandler = new InputHandler(this, plugin, "MainChatLog");

        Plugin.Commands.Register("/clearlog2", "Clear the Chat 2 chat log").Execute += ClearLog;
        Plugin.Commands.Register("/chat2").Execute += ToggleChat;

        Plugin.ClientState.Login += Login;
        Plugin.ClientState.Logout += Logout;

        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostUpdate, "ItemDetail", MoveTooltip);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostUpdate, "ActionDetail", MoveTooltip);
    }

    public void Dispose()
    {
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostUpdate, "ItemDetail", MoveTooltip);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostUpdate, "ActionDetail", MoveTooltip);

        Plugin.ClientState.Logout -= Logout;
        Plugin.ClientState.Login -= Login;
        Plugin.Commands.Register("/chat2").Execute -= ToggleChat;
        Plugin.Commands.Register("/clearlog2").Execute -= ClearLog;
    }

    private void Logout(int _, int __)
    {
        Plugin.MessageManager.ClearAllTabs();
    }

    private void Login()
    {
        Plugin.MessageManager.FilterAllTabsAsync();
    }

    public unsafe void Activated(ChatActivatedArgs args)
    {
        TellSpecial = args.TellSpecial;

        InputHandler.Activate = true;
        InputHandler.PlayedClosingSound = false;
        if (Plugin.Config.PlaySounds)
            UIGlobals.PlaySoundEffect(InputHandler.ChatOpenSfx);

        // Don't set the channel or text content when activating a disabled tab.
        if (Plugin.CurrentTab.InputDisabled)
        {
            // The closing sound would've been immediately played in this case.
            InputHandler.PlayedClosingSound = true;
            return;
        }

        if (args.AddIfNotPresent != null && !InputHandler.ChatInput.Contains(args.AddIfNotPresent))
        {
            // Replace the full chat input if it's a command
            if (args.AddIfNotPresent.StartsWith('/'))
                InputHandler.ChatInput = args.AddIfNotPresent;
            else
                InputHandler.ChatInput += args.AddIfNotPresent;
        }

        if (args.Input != null)
        {
            // Replace the full chat input if it's a command
            if (args.Input.StartsWith('/'))
                InputHandler.ChatInput = args.Input;
            else
                InputHandler.ChatInput += args.Input;
        }

        var (info, reason, target) = (args.ChannelSwitchInfo, args.TellReason, args.TellTarget);
        if (info.Channel != null)
        {
            var targetChannel = info.Channel;
            if (info.Channel is InputChannel.Tell)
            {
                if (info.Rotate != RotateMode.None)
                {
                    var idx = Plugin.CurrentTab.CurrentChannel.TempChannel != InputChannel.Tell
                        ? 0 : info.Rotate == RotateMode.Reverse
                            ? -1 : 1;

                    var tellInfo = Plugin.Functions.Chat.GetTellHistoryInfo(idx);
                    if (tellInfo != null && reason != null)
                        Plugin.CurrentTab.CurrentChannel.TempTellTarget = new TellTarget(tellInfo.Name, (ushort) tellInfo.World, tellInfo.ContentId, reason.Value);
                }
                else
                {
                    Plugin.CurrentTab.CurrentChannel.TellTarget = null;
                    if (target != null)
                    {
                        if (info.Permanent)
                        {
                            Plugin.CurrentTab.CurrentChannel.TellTarget = target;
                        }
                        else
                        {
                            Plugin.CurrentTab.CurrentChannel.UseTempChannel = true;
                            Plugin.CurrentTab.CurrentChannel.TempTellTarget = target;
                        }
                    }
                }
            }
            else
            {
                Plugin.CurrentTab.CurrentChannel.TellTarget = null;
            }

            if (info.Channel is InputChannel.Linkshell1 or InputChannel.CrossLinkshell1 && info.Rotate != RotateMode.None)
            {
                var module = UIModule.Instance();

                // If any of these operations fail, do nothing.
                if (info.Permanent)
                {
                    // Rotate using the game's code.
                    if (info.Channel == InputChannel.Linkshell1)
                    {
                        Chat.RotateLinkshellHistory(info.Rotate);
                        targetChannel = info.Channel + (uint)module->LinkshellCycle;
                    }
                    else
                    {
                        Chat.RotateCrossLinkshellHistory(info.Rotate);
                        targetChannel = info.Channel + (uint)module->CrossWorldLinkshellCycle;
                    }
                }
                else
                {
                    targetChannel = Chat.ResolveTempInputChannel(Plugin.CurrentTab.CurrentChannel.TempChannel, info.Channel.Value, info.Rotate);
                }
            }

            if (targetChannel == null || !Chat.IsChannelOrExistingLinkshell(targetChannel.Value))
            {
                Plugin.Log.Warning($"Channel was set to an invalid value '{targetChannel}', ignoring");
                return;
            }

            if (info.Permanent)
            {
                Plugin.Functions.Chat.SetChannelWithExtraChat(targetChannel);
            }
            else
            {
                Plugin.CurrentTab.CurrentChannel.UseTempChannel = true;
                Plugin.CurrentTab.CurrentChannel.TempChannel = targetChannel.Value;
            }
        }

        if (info.Text != null && InputHandler.ChatInput.Length == 0)
            InputHandler.ChatInput = info.Text;
    }

    public float GetRemainingHeightForMessageLog(bool supportsInputPreview)
    {
        var height = ImGui.GetContentRegionAvail().Y - ImGui.CalcTextSize("A").Y * 2 - ImGui.GetStyle().ItemSpacing.Y - ImGui.GetStyle().FramePadding.Y * 2;

        if (supportsInputPreview && Plugin.Config.PreviewPosition is PreviewPosition.Inside)
            height -= Plugin.InputPreview.PreviewHeight;

        return height;
    }

    public void ChangeTab(int index) {
        Plugin.ActiveCwlsTab = null;
        Plugin.ActiveLsTab = null;
        Plugin.WantedTab = index;
        InputHandler.LastActivityTime = InputHandler.FrameTime;
    }

    public void ChangeTabDelta(int offset)
    {
        var newIndex = (Plugin.LastTab + offset) % Plugin.Config.Tabs.Count;
        while (newIndex < 0)
            newIndex += Plugin.Config.Tabs.Count;
        ChangeTab(newIndex);
    }

    private void TabSwitched(Tab newTab, Tab previousTab)
    {
        // Release expanded history from the tab we're leaving to keep memory & rendering light
        if (Plugin.Config.AutoCollapseHistory && previousTab != newTab && previousTab.HistoryExpanded && !previousTab.PopOut)
            previousTab.TrimToActiveWindow();

        Plugin.MessageManager.EnsureTabLoadedAsync(newTab);

        // Use the fixed channel if set by the user, or set it to the current tabs channel if this tab wasn't accessed before
        if (newTab.Channel is not null)
            newTab.CurrentChannel.Channel = newTab.Channel.Value;
        else if (newTab.CurrentChannel.Channel is InputChannel.Invalid)
            newTab.CurrentChannel = previousTab.CurrentChannel;

        Plugin.Functions.Chat.SetChannelWithExtraChat(newTab.CurrentChannel.Channel);

        // Inform the webinterface about tab switch
        // TODO implement tabs in the webinterface
        Plugin.ServerCore.SendNewLogin();
    }

    public void BeginFrame()
    {
        DrewThisFrame = false;
    }

    public void FinalizeFrame()
    {
        if (!DrewThisFrame)
            InputHandler.InputFocused = false;
    }

    public override unsafe void PreOpenCheck()
    {
        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoFocusOnAppearing;
        if (!Plugin.Config.CanMove)
            Flags |= ImGuiWindowFlags.NoMove;

        if (!Plugin.Config.CanResize)
            Flags |= ImGuiWindowFlags.NoResize;

        if (!Plugin.Config.ShowTitleBar)
            Flags |= ImGuiWindowFlags.NoTitleBar;

        if (LastViewport == ImGuiHelpers.MainViewport.Handle && !WasDocked)
            BgAlpha = Plugin.Config.WindowAlpha / 100f;

        LastViewport = ImGui.GetWindowViewport().Handle;
        WasDocked = ImGui.IsWindowDocked();
    }

    public override bool DrawConditions()
    {
        InputHandler.FrameTime = Environment.TickCount64;
        if (IsHidden)
            return false;

        if (!Plugin.Config.HideWhenInactive || (!Plugin.Config.InactivityHideActiveDuringBattle && Plugin.InBattle) ||  InputHandler.Activate)
        {
            InputHandler.LastActivityTime =  InputHandler.FrameTime;
            return true;
        }

        var currentTab = Plugin.CurrentTab; // local to avoid calling the getter repeatedly
        var lastActivityTime = Plugin.AllTabs
            .Where(tab => !tab.PopOut && (tab.UnhideOnActivity || tab == currentTab))
            .Select(tab => tab.LastActivity)
            .Append( InputHandler.LastActivityTime)
            .Max();
        return  InputHandler.FrameTime - lastActivityTime <= 1000 * Plugin.Config.InactivityHideTimeout;
    }

    public override void PreDraw()
    {
        if (Plugin.Config.KeepInputFocus &&  InputHandler.Activate)
            ImGui.SetWindowFocus(WindowName);

        if (Plugin.Config is { OverrideStyle: true, ChosenStyle: not null })
            StyleModel.GetConfiguredStyles()?.FirstOrDefault(style => style.Name == Plugin.Config.ChosenStyle)?.Push();
    }

    public override void PostDraw()
    {
        // Set Activate to false after draw to avoid repeatedly trying to focus
        // the text input in a tab with input disabled. The usual way that
        // Activate gets disabled is via the text input callback, but that
        // doesn't get called if the input is disabled.
        if (Plugin.CurrentTab.InputDisabled)
            InputHandler.Activate = false;

        if (Plugin.Config is { OverrideStyle: true, ChosenStyle: not null })
            StyleModel.GetConfiguredStyles()?.FirstOrDefault(style => style.Name == Plugin.Config.ChosenStyle)?.Pop();
    }

    public override void OnClose()
    {
        // We force the main log to be always open
        IsOpen = true;
    }

    public override void Draw()
    {
        DrewThisFrame = true;
        try
        {
            DrawChatLog();
            AddPopOutsToDraw();
            InputHandler.AutoCompleteHandler.DrawAutoComplete();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error drawing Chat Log window");
            // Prevent recurring draw failures from constantly trying to grab
            // input focus, which breaks every other ImGui window.
            InputHandler.Activate = false;
        }
    }

    private static bool IsChatMode => Plugin.Config.PreviewPosition is PreviewPosition.Inside or PreviewPosition.Tooltip;
    private unsafe void DrawChatLog()
    {
        // Position change has applied, so we set it to null again
        Position = null;

        var currentSize = ImGui.GetWindowSize();
        var resized = LastWindowSize != currentSize;
        LastWindowSize = currentSize;
        LastWindowPos = ImGui.GetWindowPos();

        if (resized)
            LastResize.Restart();

        LastViewport = ImGui.GetWindowViewport().Handle;
        WasDocked = ImGui.IsWindowDocked();

        if (IsChatMode && Plugin.InputPreview.IsDrawable)
            Plugin.InputPreview.CalculatePreview();

        if (Plugin.Config.SidebarTabView)
            DrawTabSidebar();
        else
            DrawTabBar();

        var activeTab = Plugin.CurrentTab;

        // This tab has a fixed channel, so we force this channel to be always set as current
        if (activeTab.Channel is not null)
            activeTab.CurrentChannel.SetChannel(activeTab.Channel.Value);

        if (Plugin.Config.PreviewPosition is PreviewPosition.Inside && Plugin.InputPreview.IsDrawable)
            Plugin.InputPreview.DrawPreview();

        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
            DrawChannelName(activeTab, true);

        if (ImGuiUtil.IconButton(FontAwesomeIcon.Comment) && activeTab.Channel is null)
            ImGui.OpenPopup(ChatChannelPicker);

        if (activeTab.Channel is not null && ImGui.IsItemHovered())
            ImGuiUtil.Tooltip(Language.ChatLog_SwitcherDisabled);

        using (var popup = ImRaii.Popup(ChatChannelPicker))
        {
            if (popup)
            {
                foreach (var (name, channel) in GetValidChannels())
                    if (ImGui.Selectable(name))
                        Plugin.Functions.Chat.SetChannelWithExtraChat(channel);
            }
        }

        ImGui.SameLine();

        var buttonWidth = ImGuiUtil.CalcIconButtonSize().X;
        var showNovice = Plugin.Config.ShowNoviceNetwork && GameFunctions.GameFunctions.IsMentor();
        var buttonsRight = 1 + (showNovice ? 1 : 0) + (Plugin.Config.ShowHideButton ? 1 : 0);
        var inputWidth = ImGui.GetContentRegionAvail().X - buttonWidth * buttonsRight - ImGui.GetStyle().ItemSpacing.X * buttonsRight;
        InputHandler.DrawInputArea(activeTab, inputWidth, ref TellSpecial);

        ImGui.SameLine();

        if (ImGuiUtil.IconButton(FontAwesomeIcon.Cog))
            Plugin.SettingsWindow.Toggle();

        if (Plugin.Config.ShowHideButton)
        {
            ImGui.SameLine();
            if (ImGuiUtil.IconButton(FontAwesomeIcon.EyeSlash))
                UserHide();
        }

        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows))
            InputHandler.LastActivityTime = InputHandler.FrameTime;

        if (!showNovice)
            return;

        ImGui.SameLine();

        if (ImGuiUtil.IconButton(FontAwesomeIcon.Leaf))
            GameFunctions.GameFunctions.ClickNoviceNetworkButton();
    }

    public Dictionary<string, InputChannel> GetValidChannels()
    {
        var channels = new Dictionary<string, InputChannel>();
        foreach (var channel in Enum.GetValues<InputChannel>())
        {
            if (!channel.IsValid())
                continue;

            var name = Sheets.LogFilterSheet.FirstOrNull(row => row.LogKind == (byte) channel.ToChatType())?.Name.ToString() ?? channel.ToChatType().Name();
            if (channel.IsLinkshell())
            {
                var lsName = Chat.GetLinkshellName(channel.LinkshellIndex());
                if (string.IsNullOrWhiteSpace(lsName))
                    continue;

                name += $": {lsName}";
            }

            if (channel.IsCrossLinkshell())
            {
                var lsName = Chat.GetCrossLinkshellName(channel.LinkshellIndex());
                if (string.IsNullOrWhiteSpace(lsName))
                    continue;

                name += $": {lsName}";
            }

            // Check if the linkshell with this index is registered in
            // the ExtraChat plugin by seeing if the command is
            // registered. The command gets registered only if a
            // linkshell is assigned (and even gets unassigned if the
            // index changes!).
            if (channel.IsExtraChatLinkshell() && !Plugin.CommandManager.Commands.ContainsKey(channel.Prefix()))
                continue;

            channels.Add(name, channel);
        }

        return channels;
    }

    private Chunk[] ReadChannelName(Tab activeTab)
    {
        Chunk[] channelNameChunks;
        // Check the temp channel before others
        if (activeTab.CurrentChannel.UseTempChannel)
        {
            if (activeTab.CurrentChannel.TempTellTarget != null && activeTab.CurrentChannel.TempTellTarget.IsSet())
            {
                channelNameChunks = GenerateTellTargetName(activeTab.CurrentChannel.TempTellTarget);
            }
            else
            {
                string name;
                if (activeTab.CurrentChannel.TempChannel.IsLinkshell())
                {
                    var idx = (uint) activeTab.CurrentChannel.TempChannel - (uint) InputChannel.Linkshell1;
                    var lsName = Chat.GetLinkshellName(idx);
                    name = $"LS #{idx + 1}: {lsName}";
                }
                else if (activeTab.CurrentChannel.TempChannel.IsCrossLinkshell())
                {
                    var idx = (uint) activeTab.CurrentChannel.TempChannel - (uint) InputChannel.CrossLinkshell1;
                    var cwlsName = Chat.GetCrossLinkshellName(idx);
                    name = $"CWLS [{idx + 1}]: {cwlsName}";
                }
                else
                {
                    name = activeTab.CurrentChannel.TempChannel.ToChatType().Name();
                }

                channelNameChunks = [new TextChunk(ChunkSource.None, null, name)];
            }
        }
        else if (activeTab.CurrentChannel.TellTarget?.IsSet() == true)
        {
            channelNameChunks = GenerateTellTargetName(activeTab.CurrentChannel.TellTarget);
        }
        else if (activeTab is { Channel: { } channel })
        {
            if (channel == InputChannel.Tell && activeTab.TellTarget.IsSet())
            {
                channelNameChunks = GenerateTellTargetName(activeTab.TellTarget);
            }
            else
            {
                // We cannot lookup ExtraChat channel names from index over
                // IPC so we just don't show the name if it's the tabs channel.
                //
                // We don't call channel.ToChatType().Name() as it has the
                // long name as used in the settings window.
                channelNameChunks = [new TextChunk(ChunkSource.None, null, channel.IsExtraChatLinkshell() ? $"ECLS [{channel.LinkshellIndex() + 1}]" : channel.ToChatType().Name())];
            }
        }
        else if (Plugin.ExtraChat.ChannelOverride is var (overrideName, _))
        {
            // If the current channel is not an ExtraChat Linkshell add a warning for the user
            var warning = activeTab.CurrentChannel.Channel.IsExtraChatLinkshell()
                ? ""
                : $" (Warning: {activeTab.CurrentChannel.Channel.ToChatType().Name()})";

            channelNameChunks = [new TextChunk(ChunkSource.None, null, $"{overrideName}{warning}")];
        }
        else if (PlayerUtil.ScreenshotMode && activeTab.CurrentChannel.Channel is InputChannel.Tell && activeTab.CurrentChannel.TellTarget != null)
        {
            if (!string.IsNullOrWhiteSpace(activeTab.CurrentChannel.TellTarget.Name) && activeTab.CurrentChannel.TellTarget.World != 0)
            {
                // Note: don't use HidePlayerInString here because abbreviation settings do not affect this.
                var playerName = PlayerUtil.HashPlayer(activeTab.CurrentChannel.TellTarget.Name, activeTab.CurrentChannel.TellTarget.World);
                var world = Sheets.WorldSheet.TryGetRow(activeTab.CurrentChannel.TellTarget.World, out var worldRow)
                    ? worldRow.Name.ToString()
                    : "???";

                channelNameChunks =
                [
                    new TextChunk(ChunkSource.None, null, "Tell "),
                    new TextChunk(ChunkSource.None, null, playerName),
                    new IconChunk(ChunkSource.None, null, BitmapFontIcon.CrossWorld),
                    new TextChunk(ChunkSource.None, null, world),
                ];
            }
            else
            {
                // We still need to censor the name if we couldn't read valid data.
                channelNameChunks = [new TextChunk(ChunkSource.None, null, "Tell")];
            }
        }
        else
        {
            channelNameChunks = activeTab.CurrentChannel.Name.Count > 0
                ? activeTab.CurrentChannel.Name.ToArray()
                : [new TextChunk(ChunkSource.None, null, activeTab.CurrentChannel.Channel.ToChatType().Name())];
        }

        return channelNameChunks;
    }

    private Chunk[] GenerateTellTargetName(TellTarget tellTarget)
    {
        var playerName = tellTarget.Name;
        if (PlayerUtil.ScreenshotMode)
            // Note: don't use HidePlayerInString here because
            // abbreviation settings do not affect this.
            playerName = PlayerUtil.HashPlayer(tellTarget.Name, tellTarget.World);

        var world = Sheets.WorldSheet.TryGetRow(tellTarget.World, out var worldRow)
            ? worldRow.Name.ToString()
            : "???";

        return
        [
            new TextChunk(ChunkSource.None, null, "Tell "),
            new TextChunk(ChunkSource.None, null, playerName),
            new IconChunk(ChunkSource.None, null, BitmapFontIcon.CrossWorld),
            new TextChunk(ChunkSource.None, null, world)
        ];
    }

    public void UserHide()
    {
        CurrentHideState = HideState.User;
    }

    public void DrawMessageLog(Tab tab, PayloadHandler handler, float childHeight, bool switchedTab)
    {
        Plugin.MessageManager.EnsureTabLoadedAsync(tab);

        using var child = ImRaii.Child("##chat2-messages", new Vector2(-1, childHeight));
        if (!child.Success)
            return;

        var jumpToBottom = DrawHistoryHeader(tab);

        bool atBottom;
        if (tab.DisplayTimestamp && Plugin.Config.PrettierTimestamps)
            atBottom = DrawLogTableStyle(tab, handler, switchedTab || jumpToBottom);
        else
            atBottom = DrawLogNormalStyle(tab, handler, switchedTab || jumpToBottom);

        if (atBottom)
            tab.HasNewWhileScrolledUp = false;

        // Auto-load older messages when scrolled to the top
        if (Plugin.Config.AutoLoadHistoryOnScroll
            && !switchedTab
            && !jumpToBottom
            && !tab.IsLoadingHistory
            && tab.HasOlderHistory
            && ImGui.GetScrollMaxY() > 4f
            && ImGui.GetScrollY() <= 4f
            && InputHandler.FrameTime - tab.LastAutoLoadTime >= 450)
        {
            tab.LastAutoLoadTime = InputHandler.FrameTime;
            TriggerLoadOlderMessages(tab);
        }

        // Floating "Jump to latest" pill when scrolled up
        var lineH = ImGui.GetTextLineHeightWithSpacing();
        if (!switchedTab
            && !jumpToBottom
            && ImGui.GetScrollMaxY() > 20f
            && ImGui.GetScrollY() < ImGui.GetScrollMaxY() - lineH * 2f)
        {
            DrawJumpToLatestPill(tab);
        }
    }

    private void TriggerLoadOlderMessages(Tab tab)
    {
        Guid? anchorId = null;
        try
        {
            using var msgs = tab.Messages.GetReadOnly(1);
            if (msgs.Count > 0)
                anchorId = msgs[0].Id;
        }
        catch (ApplicationException)
        {
        }

        Plugin.MessageManager.LoadOlderMessagesAsync(tab, anchorId, ImGui.GetFrameHeightWithSpacing());
    }

    private static void DrawJumpToLatestPill(Tab tab)
    {
        var label = tab.HasNewWhileScrolledUp ? "New messages \u2193" : "Jump to latest \u2193";
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 10f * scale;
        var padY = 4f * scale;
        var textSize = ImGui.CalcTextSize(label);
        var btnSize = new Vector2(textSize.X + padX * 2f, textSize.Y + padY * 2f);
        var margin = 10f * scale;

        var scrollY = ImGui.GetScrollY();
        var viewW = ImGui.GetWindowContentRegionMax().X;
        var viewH = ImGui.GetWindowHeight();

        var savedCursor = ImGui.GetCursorPos();
        ImGui.SetCursorPos(new Vector2(
            Math.Max(margin, viewW - btnSize.X - margin),
            Math.Max(0f, scrollY + viewH - btnSize.Y - margin)));

        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, btnSize.Y * 0.5f))
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(padX, padY)))
        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.16f, 0.14f, 0.24f, 0.92f)))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.24f, 0.20f, 0.36f, 0.98f)))
        using (ImRaii.PushColor(ImGuiCol.ButtonActive, new Vector4(0.30f, 0.25f, 0.45f, 1.0f)))
        {
            if (ImGui.Button($"{label}##jump-to-latest"))
            {
                if (Plugin.Config.AutoCollapseHistory && tab.HistoryExpanded)
                    tab.TrimToActiveWindow();
                tab.HasNewWhileScrolledUp = false;
                ImGui.SetScrollY(ImGui.GetScrollMaxY());
            }
        }

        ImGui.SetCursorPos(savedCursor);
    }

    private bool DrawHistoryHeader(Tab tab)
    {
        var jumpToBottom = false;
        if (!tab.IsLoadingHistory && !tab.HasOlderHistory && !tab.HistoryExpanded)
            return false;

        using var id = ImRaii.PushId("history-header");
        if (tab.IsLoadingHistory)
        {
            ImGui.TextDisabled("Loading older messages...");
        }
        else if (tab.HasOlderHistory)
        {
            if (ImGui.SmallButton($"Load older messages (+{Plugin.Config.HistoryPageSize})"))
                TriggerLoadOlderMessages(tab);
        }

        if (tab.HistoryExpanded)
        {
            if (tab.IsLoadingHistory || tab.HasOlderHistory)
                ImGui.SameLine();

            if (ImGui.SmallButton("Back to latest"))
            {
                tab.TrimToActiveWindow();
                jumpToBottom = true;
            }
        }

        ImGui.Separator();
        return jumpToBottom;
    }

    private bool DrawLogNormalStyle(Tab tab, PayloadHandler handler, bool switchedTab)
    {
        bool restoredAnchor;
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
            restoredAnchor = DrawMessages(tab, handler, false);

        var atBottom = ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 2f;
        HandleAutoCollapseAtBottom(tab, atBottom, switchedTab);

        if (!restoredAnchor && (switchedTab || atBottom))
            ImGui.SetScrollHereY(1f);

        handler.Draw();
        return atBottom || switchedTab;
    }

    private bool DrawLogTableStyle(Tab tab, PayloadHandler handler, bool switchedTab)
    {
        var compact = Plugin.Config.MoreCompactPretty;
        var oldItemSpacing = ImGui.GetStyle().ItemSpacing;
        var oldCellPadding = ImGui.GetStyle().CellPadding;

        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
        using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, oldCellPadding with { Y = 0 }, compact))
        {
            using var table = ImRaii.Table("timestamp-table", 2, ImGuiTableFlags.PreciseWidths);
            if (!table.Success)
                return true;

            ImGui.TableSetupColumn("timestamps", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("messages", ImGuiTableColumnFlags.WidthStretch);

            var restoredAnchor = DrawMessages(tab, handler, true, compact, oldCellPadding.Y);

            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, oldItemSpacing))
            using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, oldCellPadding))
            {
                // Custom styles can have cellPadding that go above 4, which GetScrollY isn't respecting
                var cellPaddingOffset = !compact && oldCellPadding.Y > 4f ? oldCellPadding.Y - 4f : 0f;
                var atBottom = ImGui.GetScrollY() + cellPaddingOffset >= ImGui.GetScrollMaxY() - 2f;
                HandleAutoCollapseAtBottom(tab, atBottom, switchedTab);

                if (!restoredAnchor && (switchedTab || atBottom))
                    ImGui.SetScrollHereY(1f);

                handler.Draw();
                return atBottom || switchedTab;
            }
        }
    }

    private void HandleAutoCollapseAtBottom(Tab tab, bool atBottom, bool switchedTab)
    {
        if (!Plugin.Config.AutoCollapseHistory || !tab.HistoryExpanded)
        {
            tab.BottomPinnedSince = 0;
            return;
        }

        if (atBottom && !switchedTab)
        {
            if (tab.BottomPinnedSince == 0)
                tab.BottomPinnedSince = InputHandler.FrameTime;
            else if (InputHandler.FrameTime - tab.BottomPinnedSince >= 1500)
                tab.TrimToActiveWindow();
        }
        else
        {
            tab.BottomPinnedSince = 0;
        }
    }

    private static void EmitVerticalSpacer(float height, bool isTable, float rowPaddingY)
    {
        if (height <= 0.5f)
            return;

        if (isTable)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(1);
            height = Math.Max(0f, height - rowPaddingY);
        }

        if (height > 0.5f)
            ImGui.Dummy(new Vector2(1f, height));
    }

    private static string FormatDateDivider(DateTime localDate)
    {
        var today = DateTime.Now.Date;
        if (localDate == today)
            return "Today";
        if (localDate == today.AddDays(-1))
            return "Yesterday";
        return localDate.Year == today.Year
            ? localDate.ToString("MMM d")
            : localDate.ToString("MMM d, yyyy");
    }

    private static void DrawDateDivider(DateTime localDate, bool isTable)
    {
        var label = FormatDateDivider(localDate);
        var scale = ImGuiHelpers.GlobalScale;
        var vPad = 3f * scale;

        if (isTable)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(1);
        }

        var availW = ImGui.GetContentRegionAvail().X;
        var textSize = ImGui.CalcTextSize(label);
        var startScreen = ImGui.GetCursorScreenPos();
        var totalH = textSize.Y + vPad * 2f;

        ImGui.Dummy(new Vector2(Math.Max(1f, availW), totalH));

        var drawList = ImGui.GetWindowDrawList();
        var centerY = startScreen.Y + totalH * 0.5f;
        var textX = startScreen.X + Math.Max(0f, (availW - textSize.X) * 0.5f);
        var gap = 8f * scale;
        var lineCol = ImGui.GetColorU32(ImGuiCol.Separator);
        var textCol = ImGui.GetColorU32(ImGuiCol.TextDisabled);

        if (textX - gap > startScreen.X)
            drawList.AddLine(new Vector2(startScreen.X, centerY), new Vector2(textX - gap, centerY), lineCol, 1f);
        if (textX + textSize.X + gap < startScreen.X + availW)
            drawList.AddLine(new Vector2(textX + textSize.X + gap, centerY), new Vector2(startScreen.X + availW, centerY), lineCol, 1f);

        drawList.AddText(new Vector2(textX, startScreen.Y + vPad), textCol, label);
    }

    private bool DrawMessages(Tab tab, PayloadHandler handler, bool isTable, bool moreCompact = false, float oldCellPaddingY = 0)
    {
        var restoredAnchor = false;
        try
        {
            // This may produce ApplicationException which is catched below.
            using var messages = tab.Messages.GetReadOnly(3);
            if (messages.Count == 0)
                return false;

            if (LastResize is { IsRunning: true, Elapsed.TotalSeconds: > 0.25 })
            {
                LastResize.Stop();
                LastResize.Reset();
                tab.MessageHeights.Clear();
            }

            var maxLines = Math.Max(Plugin.Config.MaxLinesToRender, Plugin.Config.InitialMessagesPerTab);
            var startLine = messages.Count > maxLines ? messages.Count - maxLines : 0;

            // Build display list (collapsed runs when enabled, otherwise direct indices).
            var collapseDuplicates = Plugin.Config.CollapseDuplicateMessages;
            var displayCount = messages.Count - startLine;
            List<(int Index, int RepeatCount)>? collapsed = null;
            if (collapseDuplicates)
            {
                collapsed = new List<(int, int)>(displayCount);
                int? lastHash = null;
                for (var i = startLine; i < messages.Count; i++)
                {
                    var h = messages[i].Hash;
                    if (lastHash == h && collapsed.Count > 0)
                    {
                        var last = collapsed[^1];
                        collapsed[^1] = (last.Index, last.RepeatCount + 1);
                    }
                    else
                    {
                        collapsed.Add((i, 1));
                        lastHash = h;
                    }
                }

                displayCount = collapsed.Count;
            }

            if (displayCount == 0)
                return false;

            var rowPaddingY = isTable && !moreCompact ? oldCellPaddingY * 2f : 0f;
            var defaultRowHeight = ImGui.GetTextLineHeightWithSpacing() + rowPaddingY;
            var showDateDividers = Plugin.Config.ShowDateDividers;
            var dividerHeight = ImGui.GetTextLineHeight() + 6f * ImGuiHelpers.GlobalScale + rowPaddingY;

            // Compute visible range in pure C# math — O(visible) ImGui calls per frame.
            var scrollY = ImGui.GetScrollY();
            var viewHeight = ImGui.GetWindowHeight();
            var baseCursorY = ImGui.GetCursorPosY();
            var topCull = Math.Max(0f, scrollY - baseCursorY - viewHeight * 0.5f);
            var bottomCull = Math.Max(0f, scrollY - baseCursorY + viewHeight * 1.5f);

            var anchorId = tab.AnchorMessageId;
            float? anchorY = null;

            var firstVisible = -1;
            var lastVisible = displayCount - 1;
            var topSpacerHeight = 0f;
            var bottomSpacerHeight = 0f;
            var y = 0f;
            DateTime? prevDate = null;
            DateTime? dateBeforeFirstVisible = null;

            for (var d = 0; d < displayCount; d++)
            {
                var msgIndex = collapsed != null ? collapsed[d].Index : startLine + d;
                var msg = messages[msgIndex];
                var msgDate = showDateDividers ? msg.Date.ToLocalTime().Date : default;
                var hasDivider = showDateDividers && prevDate != msgDate;
                var rowExtra = hasDivider ? dividerHeight : 0f;

                var h = (tab.MessageHeights.TryGetValue(msg.Id, out var cachedH)
                    ? cachedH + rowPaddingY
                    : defaultRowHeight) + rowExtra;

                if (anchorId.HasValue && msg.Id == anchorId.Value)
                    anchorY = baseCursorY + y + rowExtra;

                if (firstVisible == -1)
                {
                    if (y + h >= topCull)
                    {
                        firstVisible = d;
                        topSpacerHeight = y;
                        dateBeforeFirstVisible = prevDate;
                    }
                }
                else if (y > bottomCull)
                {
                    lastVisible = d - 1;
                    var rPrevDate = prevDate;
                    for (var r = d; r < displayCount; r++)
                    {
                        var rIdx = collapsed != null ? collapsed[r].Index : startLine + r;
                        var rMsg = messages[rIdx];
                        var rDate = showDateDividers ? rMsg.Date.ToLocalTime().Date : default;
                        var rExtra = showDateDividers && rPrevDate != rDate ? dividerHeight : 0f;
                        rPrevDate = rDate;

                        var rh = (tab.MessageHeights.TryGetValue(rMsg.Id, out var rCached)
                            ? rCached + rowPaddingY
                            : defaultRowHeight) + rExtra;
                        if (anchorId.HasValue && !anchorY.HasValue && rMsg.Id == anchorId.Value)
                            anchorY = baseCursorY + y + bottomSpacerHeight + rExtra;
                        bottomSpacerHeight += rh;
                    }

                    break;
                }

                prevDate = msgDate;
                y += h;
            }

            if (firstVisible == -1)
            {
                firstVisible = Math.Max(0, displayCount - 1);
                topSpacerHeight = Math.Max(0f, y - defaultRowHeight);
            }

            if (anchorY.HasValue)
            {
                ImGui.SetScrollY(Math.Max(0f, anchorY.Value - tab.AnchorOffsetFromTop));
                tab.AnchorMessageId = null;
                restoredAnchor = true;
            }

            EmitVerticalSpacer(topSpacerHeight, isTable, rowPaddingY);

            var lastTimestamp = string.Empty;
            var renderPrevDate = dateBeforeFirstVisible;
            for (var d = firstVisible; d <= lastVisible; d++)
            {
                var msgIndex = collapsed != null ? collapsed[d].Index : startLine + d;
                var repeatCount = collapsed != null ? collapsed[d].RepeatCount : 1;
                var message = messages[msgIndex];
                var localTime = message.Date.ToLocalTime();

                if (showDateDividers && renderPrevDate != localTime.Date)
                {
                    DrawDateDivider(localTime.Date, isTable);
                    renderPrevDate = localTime.Date;
                    lastTimestamp = string.Empty;
                }

                if (isTable)
                    ImGui.TableNextRow();

                var rowStartY = ImGui.GetCursorPosY();

                if (isTable)
                    ImGui.TableSetColumnIndex(0);

                if (tab.DisplayTimestamp)
                {
                    var timestamp = localTime.ToString("t", !Plugin.Config.Use24HourClock ? null : CultureInfo.CreateSpecificCulture("de-DE"));
                    if (isTable)
                    {
                        if (!Plugin.Config.HideSameTimestamps || timestamp != lastTimestamp)
                        {
                            lastTimestamp = timestamp;
                            ImGui.TextUnformatted(timestamp);

                            if (ImGui.IsItemHovered())
                                ImGuiUtil.Tooltip(localTime.ToString("F"));
                        }
                        else
                        {
                            ImGui.TextUnformatted("");
                        }
                    }
                    else
                    {
                        InputHandler.ChunkHandler.DrawChunk(new TextChunk(ChunkSource.None, null, $"[{timestamp}] ") { Foreground = 0xFFFFFFFF, Color = ColourUtil.RgbaToVector4(0xFFFFFFFF)});
                        ImGui.SameLine();
                    }
                }

                if (isTable)
                    ImGui.TableSetColumnIndex(1);

                var lineWidth = ImGui.GetContentRegionAvail().X;
                if (message.Sender.Count > 0)
                {
                    InputHandler.ChunkHandler.DrawChunks(message.Sender, true, handler, lineWidth);
                    ImGui.SameLine();
                }

                if (message.Content.Count == 0)
                    InputHandler.ChunkHandler.DrawChunks([new TextChunk(ChunkSource.Content, null, " ")], true, handler, lineWidth);
                else
                    InputHandler.ChunkHandler.DrawChunks(message.Content, true, handler, lineWidth);

                if (repeatCount > 1)
                {
                    ImGui.SameLine();
                    InputHandler.ChunkHandler.DrawChunks(
                        [new TextChunk(ChunkSource.None, null, $" ({repeatCount}x)") { FallbackColor = ChatType.System, Italic = true }],
                        true,
                        handler,
                        ImGui.GetContentRegionAvail().X
                    );
                }

                var measuredHeight = ImGui.GetCursorPosY() - rowStartY;
                if (measuredHeight > 0.5f)
                    tab.MessageHeights[message.Id] = measuredHeight;
            }

            EmitVerticalSpacer(bottomSpacerHeight, isTable, rowPaddingY);
        }
        catch (ApplicationException)
        {
            // We couldn't get a reader lock on messages within 3ms, so
            // don't draw anything (and don't log a warning either).
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Error drawing chat log");
        }

        return restoredAnchor;
    }

    private void DrawTabBar()
    {
        using var tabBar = ImRaii.TabBar("##chat2-tabs");
        if (!tabBar.Success)
            return;

        var previousTab = Plugin.CurrentTab;
        for (var tabI = 0; tabI < Plugin.Config.Tabs.Count; tabI++)
        {
            var tab = Plugin.Config.Tabs[tabI];
            if (tab.PopOut)
                continue;

            var unread = (Plugin.ActiveCwlsTab == null && Plugin.ActiveLsTab == null && tabI == Plugin.LastTab) || tab.UnreadMode == UnreadMode.None || tab.Unread == 0 ? "" : $" ({tab.Unread})";
            var flags = ImGuiTabItemFlags.None;
            if (Plugin.WantedTab == tabI)
                flags |= ImGuiTabItemFlags.SetSelected;

            using var tabItem = ImRaii.TabItem($"{tab.Name}{unread}###log-tab-{tabI}", flags);
            DrawTabContextMenu(tab, tabI);

            if (!tabItem.Success)
                continue;

            var hasTabSwitched = Plugin.ActiveCwlsTab != null || Plugin.ActiveLsTab != null || Plugin.LastTab != tabI;
            Plugin.ActiveCwlsTab = null;
            Plugin.ActiveLsTab = null;
            Plugin.LastTab = tabI;

            if (hasTabSwitched)
                TabSwitched(tab, previousTab);

            tab.Unread = 0;
            DrawMessageLog(tab, InputHandler.PayloadHandler, GetRemainingHeightForMessageLog(true), hasTabSwitched);
        }

        Plugin.WantedTab = null;
    }

    private void DrawTabSidebar()
    {
        using var tabTable = ImRaii.Table("tabs-table", 2, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Resizable);
        if (!tabTable.Success)
            return;

        ImGui.TableSetupColumn("tabs", ImGuiTableColumnFlags.WidthStretch, 1);
        ImGui.TableSetupColumn("chat", ImGuiTableColumnFlags.WidthStretch, 4);

        ImGui.TableNextColumn();

        var hasTabSwitched = false;
        var childHeight = GetRemainingHeightForMessageLog(true);
        using (var child = ImRaii.Child("##chat2-tab-sidebar", new Vector2(-1, childHeight)))
        {
            if (child)
            {
                var previousTab = Plugin.CurrentTab;
                for (var tabI = 0; tabI < Plugin.Config.Tabs.Count; tabI++)
                {
                    var tab = Plugin.Config.Tabs[tabI];
                    if (tab.PopOut)
                        continue;

                    var isSelected = (Plugin.ActiveCwlsTab == null && Plugin.ActiveLsTab == null && Plugin.LastTab == tabI) || Plugin.WantedTab == tabI;
                    var showUnread = !isSelected && tab.UnreadMode != UnreadMode.None && tab.Unread > 0;
                    var clicked = ImGui.Selectable($"{tab.Name}###log-tab-{tabI}", isSelected);
                    if (showUnread)
                        DrawSidebarUnreadBadge(tab.Unread, null);
                    DrawTabContextMenu(tab, tabI);

                    if (!clicked && Plugin.WantedTab != tabI)
                        continue;

                    hasTabSwitched = Plugin.ActiveCwlsTab != null || Plugin.ActiveLsTab != null || Plugin.LastTab != tabI;
                    Plugin.ActiveCwlsTab = null;
                    Plugin.ActiveLsTab = null;
                    Plugin.LastTab = tabI;
                    if (hasTabSwitched)
                        TabSwitched(tab, previousTab);
                }

                if (Plugin.Config.ShowCwlsSidebarGroup)
                {
                    ImGui.Separator();
                    DrawLinkshellSidebarDropdown(
                        "CWLS",
                        "cwls",
                        Plugin.CwlsTabs,
                        isCrossWorld: true,
                        Plugin.Config.HideEmptyCwlsSlots,
                        Plugin.Config.HighlightUnreadCwls,
                        Plugin.Config.CwlsUnreadHighlightColor,
                        previousTab,
                        ref hasTabSwitched);
                }

                if (Plugin.Config.ShowLsSidebarGroup)
                {
                    ImGui.Separator();
                    DrawLinkshellSidebarDropdown(
                        "LS",
                        "ls",
                        Plugin.LsTabs,
                        isCrossWorld: false,
                        Plugin.Config.HideEmptyLsSlots,
                        Plugin.Config.HighlightUnreadCwls,
                        Plugin.Config.CwlsUnreadHighlightColor,
                        previousTab,
                        ref hasTabSwitched);
                }
            }
        }

        ImGui.TableNextColumn();

        var activeTab = Plugin.CurrentTab;
        activeTab.Unread = 0;
        DrawMessageLog(activeTab, InputHandler.PayloadHandler, childHeight, hasTabSwitched);

        Plugin.WantedTab = null;
        Plugin.WantedCwlsTab = null;
        Plugin.WantedLsTab = null;
    }

    private static void DrawSidebarUnreadBadge(uint unreadCount, Vector4? accentColor)
    {
        var itemMin = ImGui.GetItemRectMin();
        var itemMax = ImGui.GetItemRectMax();
        var badgeText = $"({unreadCount})";
        var textSize = ImGui.CalcTextSize(badgeText);
        var padX = 4f * ImGuiHelpers.GlobalScale;
        var winRight = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        var badgeX = Math.Max(itemMin.X, winRight - textSize.X - padX);
        var badgeY = itemMin.Y + (itemMax.Y - itemMin.Y - textSize.Y) * 0.5f;

        var drawList = ImGui.GetWindowDrawList();
        var bgCol = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
        var backdrop = ImGui.ColorConvertFloat4ToU32(new Vector4(bgCol.X, bgCol.Y, bgCol.Z, Math.Max(bgCol.W, 0.92f)));
        drawList.AddRectFilled(
            new Vector2(badgeX - padX, itemMin.Y),
            new Vector2(winRight, itemMax.Y),
            backdrop,
            3f * ImGuiHelpers.GlobalScale);

        var textCol = accentColor.HasValue
            ? ImGui.ColorConvertFloat4ToU32(accentColor.Value)
            : ImGui.GetColorU32(ImGuiCol.Text);
        drawList.AddText(new Vector2(badgeX, badgeY), textCol, badgeText);
    }

    private void DrawLinkshellSidebarDropdown(
        string groupTitle,
        string idPrefix,
        Tab[] groupTabs,
        bool isCrossWorld,
        bool hideEmpty,
        bool highlightEnabled,
        Vector4 highlightColor,
        Tab previousTab,
        ref bool hasTabSwitched)
    {
        var activeSlot = isCrossWorld ? Plugin.ActiveCwlsTab : Plugin.ActiveLsTab;
        var wantedSlot = isCrossWorld ? Plugin.WantedCwlsTab : Plugin.WantedLsTab;

        uint totalUnread = 0;
        for (var i = 0; i < groupTabs.Length; i++)
        {
            if (activeSlot != i)
                totalUnread += groupTabs[i].Unread;
        }

        var highlightHeader = highlightEnabled && totalUnread > 0;

        bool treeOpen;
        using (ImRaii.PushColor(ImGuiCol.Text, highlightColor, highlightHeader))
            treeOpen = ImGui.TreeNodeEx($"{groupTitle}###{idPrefix}-sidebar-group", ImGuiTreeNodeFlags.SpanAvailWidth);

        if (totalUnread > 0)
            DrawSidebarUnreadBadge(totalUnread, highlightEnabled ? highlightColor : null);

        if (!treeOpen)
            return;

        try
        {
            var drawnCount = 0;
            for (var i = 0; i < groupTabs.Length; i++)
            {
                var slotTab = groupTabs[i];
                var slotName = isCrossWorld
                    ? Chat.GetCrossLinkshellName((uint)i)
                    : Chat.GetLinkshellName((uint)i);
                var isEmpty = string.IsNullOrWhiteSpace(slotName);
                var isSelected = activeSlot == i || wantedSlot == i;

                if (hideEmpty && isEmpty && !isSelected)
                    continue;

                drawnCount++;
                slotTab.Name = isEmpty ? $"{groupTitle} {i + 1}" : $"[{i + 1}] {slotName}";

                var hasUnread = !isSelected && slotTab.Unread > 0;
                var shouldHighlight = highlightEnabled && hasUnread;
                var label = isEmpty
                    ? $"{i + 1}. (Empty)###{idPrefix}-tab-{i}"
                    : $"{i + 1}. {slotName}###{idPrefix}-tab-{i}";

                var textCol = shouldHighlight
                    ? highlightColor
                    : isEmpty
                        ? ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]
                        : ImGui.GetStyle().Colors[(int)ImGuiCol.Text];

                bool clicked;
                using (ImRaii.PushColor(ImGuiCol.Text, textCol))
                    clicked = ImGui.Selectable(label, isSelected);

                if (shouldHighlight)
                {
                    var tint = ImGui.ColorConvertFloat4ToU32(highlightColor with { W = Math.Clamp(highlightColor.W * 0.18f, 0.05f, 0.35f) });
                    ImGui.GetWindowDrawList().AddRectFilled(
                        ImGui.GetItemRectMin(),
                        ImGui.GetItemRectMax(),
                        tint,
                        2f * ImGuiHelpers.GlobalScale);
                }

                if (hasUnread)
                    DrawSidebarUnreadBadge(slotTab.Unread, highlightEnabled ? highlightColor : null);

                using (var ctx = ImRaii.ContextPopupItem($"{idPrefix}-context-menu-{i}"))
                {
                    if (ctx.Success)
                    {
                        if (ImGui.Selectable("Clear log"))
                            slotTab.Clear();
                    }
                }

                if (!clicked && wantedSlot != i)
                    continue;

                hasTabSwitched = activeSlot != i;
                if (isCrossWorld)
                {
                    Plugin.ActiveCwlsTab = i;
                    Plugin.ActiveLsTab = null;
                }
                else
                {
                    Plugin.ActiveLsTab = i;
                    Plugin.ActiveCwlsTab = null;
                }

                slotTab.Unread = 0;
                if (hasTabSwitched)
                    TabSwitched(slotTab, previousTab);
            }

            if (drawnCount == 0)
                ImGui.TextDisabled($"No {groupTitle} joined");
        }
        finally
        {
            ImGui.TreePop();
        }
    }

    private void DrawTabContextMenu(Tab tab, int i)
    {
        using var contextMenu = ImRaii.ContextPopupItem($"tab-context-menu-{i}");
        if (!contextMenu.Success)
            return;

        var anyChanged = false;
        var tabs = Plugin.Config.Tabs;

        ImGui.SetNextItemWidth(250f * ImGuiHelpers.GlobalScale);
        if (ImGui.InputText("##tab-name", ref tab.Name, 128))
            anyChanged = true;

        if (ImGuiUtil.IconButton(FontAwesomeIcon.TrashAlt, tooltip: Language.ChatLog_Tabs_Delete))
        {
            tabs.RemoveAt(i);
            Plugin.WantedTab = 0;

            anyChanged = true;
        }

        ImGui.SameLine();

        var (leftIcon, leftTooltip) = Plugin.Config.SidebarTabView
            ? (FontAwesomeIcon.ArrowUp, Language.ChatLog_Tabs_MoveUp)
            : (FontAwesomeIcon.ArrowLeft, Language.ChatLog_Tabs_MoveLeft);
        if (ImGuiUtil.IconButton(leftIcon, tooltip: leftTooltip) && i > 0)
        {
            (tabs[i - 1], tabs[i]) = (tabs[i], tabs[i - 1]);
            ImGui.CloseCurrentPopup();
            anyChanged = true;
        }

        ImGui.SameLine();

        var (rightIcon, rightTooltip) = Plugin.Config.SidebarTabView
            ? (FontAwesomeIcon.ArrowDown, Language.ChatLog_Tabs_MoveDown)
            : (FontAwesomeIcon.ArrowRight, Language.ChatLog_Tabs_MoveRight);
        if (ImGuiUtil.IconButton(rightIcon, tooltip: rightTooltip) && i < tabs.Count - 1)
        {
            (tabs[i + 1], tabs[i]) = (tabs[i], tabs[i + 1]);
            ImGui.CloseCurrentPopup();
            anyChanged = true;
        }

        ImGui.SameLine();
        if (ImGuiUtil.IconButton(FontAwesomeIcon.WindowRestore, tooltip: Language.ChatLog_Tabs_PopOut))
        {
            tab.PopOut = true;
            anyChanged = true;
        }

        if (anyChanged)
            Plugin.SaveConfig();
    }

    private void AddPopOutsToDraw()
    {
        if (PopOutDocked.Count != Plugin.Config.Tabs.Count)
        {
            PopOutDocked.Clear();
            PopOutDocked.AddRange(Enumerable.Repeat(false, Plugin.Config.Tabs.Count));
        }

        for (var i = 0; i < Plugin.Config.Tabs.Count; i++)
        {
            var tab = Plugin.Config.Tabs[i];
            if (!tab.PopOut)
                continue;

            if (PopOutWindows.Contains(tab.Identifier))
                continue;

            var window = new Popout(Plugin, tab, i);

            Plugin.WindowSystem.AddWindow(window);
            PopOutWindows.Add(tab.Identifier);
        }
    }
}
