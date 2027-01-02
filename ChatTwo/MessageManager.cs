using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ChatTwo.Code;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Hooking;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Text.Expressions;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace ChatTwo;

public class MessageManager : IAsyncDisposable
{
    public const int MessageDisplayLimit = 10_000;

    private Plugin Plugin { get; }
    public MessageStore Store { get; }

    private Dictionary<ChatType, NameFormatting> Formats { get; } = [];
    private ulong LastContentId { get; set; }

    // Messages go into the PendingSync queue first, which will be consumed one
    // at a time in the main thread. This is to delay the async processing until
    // after we've received the content ID from the ContentIdResolver hook.
    //
    // After that, the message is enqueued in the PendingAsync queue, which will
    // be consumed in a separate thread and perform more processing (emotes,
    // URLs) as well as inserting the message into the database.
    private Queue<PendingMessage> PendingSync { get; } = [];
    private PendingMessage? LastPendingSync;
    private ConcurrentQueue<PendingMessage> PendingAsync { get; } = [];
    private readonly AutoResetEvent PendingAsyncSignal = new(false);
    private readonly Thread PendingMessageThread;
    private readonly CancellationTokenSource PendingThreadCancellationToken = new();
    private ulong LastGlobalParamRefreshFrame = ulong.MaxValue;

    private Hook<RaptureLogModule.Delegates.AddMsgSourceEntry>? ContentIdResolverHook { get; init; }

    public ulong CurrentContentId
    {
        get
        {
            var contentId = Plugin.PlayerState.ContentId;
            return contentId == 0 ? LastContentId : contentId;
        }
    }

    public unsafe MessageManager(Plugin plugin)
    {
        Plugin = plugin;

        try
        {
            Store = new MessageStore(plugin, DatabasePath());
        }
        catch(Exception ex)
        {
            // migration failed, so we create a new database
            if (Plugin.Config.MigrationStatus == MigrationStatus.Failed)
            {
                Plugin.Log.Warning("Migration failed, attempting fresh database");
                Store = new MessageStore(plugin, DatabasePath());

                Plugin.Config.MigrationStatus = MigrationStatus.Finished;
                Plugin.SaveConfig();
            }
            else
            {
                // Something else went wrong, rethrow
                Plugin.Log.Error(ex, "Failed to open database");
                throw;
            }
        }

        PendingMessageThread = new Thread(() => ProcessPendingMessages(PendingThreadCancellationToken.Token));
        PendingMessageThread.Start();

        ContentIdResolverHook = Plugin.GameInteropProvider.HookFromAddress<RaptureLogModule.Delegates.AddMsgSourceEntry>(RaptureLogModule.MemberFunctionPointers.AddMsgSourceEntry, ContentIdResolver);
        ContentIdResolverHook.Enable();

        Plugin.ChatGui.ChatMessageUnhandled += ChatMessage;
        Plugin.Framework.Update += OnFrameworkUpdate;
        Plugin.ClientState.Logout += Logout;
    }

    public async ValueTask DisposeAsync()
    {
        ContentIdResolverHook?.Dispose();
        Plugin.ClientState.Logout -= Logout;
        Plugin.Framework.Update -= OnFrameworkUpdate;
        Plugin.ChatGui.ChatMessageUnhandled -= ChatMessage;

        await PendingThreadCancellationToken.CancelAsync();
        PendingAsyncSignal.Set();
        var timeout = 10_000; // 10s
        while (timeout > 0)
        {
            if (!PendingMessageThread.IsAlive)
                break;

            timeout -= 100;
            await Task.Delay(100);
            Plugin.Log.Debug("Sleeping because PendingMessageThread thread still alive");
        }

        PendingAsyncSignal.Dispose();
        Store.Dispose();
    }

    public static string DatabasePath()
    {
        return Path.Join(Plugin.Interface.ConfigDirectory.FullName, "chat-sqlite.db");
    }

    private void Logout(int _, int __)
    {
        LastContentId = 0;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var contentId = Plugin.PlayerState.ContentId;
        if (contentId != 0)
            LastContentId = contentId;

        if (PendingSync.Count == 0)
            return;

        // Drain the PendingSync queue into the PendingAsync queue and wake the worker once.
        while (PendingSync.TryDequeue(out var pending))
            PendingAsync.Enqueue(pending);
        LastPendingSync = null;
        PendingAsyncSignal.Set();
    }

    private void ProcessPendingMessages(CancellationToken token)
    {
        var batch = new List<PendingMessage>(32);
        var toPersist = new List<Message>(32);

        while (!token.IsCancellationRequested)
        {
            if (PendingAsync.IsEmpty)
            {
                PendingAsyncSignal.WaitOne(250);
                continue;
            }

            batch.Clear();
            while (batch.Count < 64 && PendingAsync.TryDequeue(out var pending))
                batch.Add(pending);

            if (batch.Count == 0)
                continue;

            toPersist.Clear();
            for (var i = 0; i < batch.Count; i++)
            {
                try
                {
                    var message = BuildMessage(batch[i]);
                    var isBattle = message.Code.IsBattle();
                    var isCraftOrGather = message.Code.IsCraftOrGather();
                    if ((!isBattle && !isCraftOrGather) || (isBattle && Plugin.Config.DatabaseBattleMessages) || (isCraftOrGather && Plugin.Config.DatabaseGatherCraftMessages))
                        toPersist.Add(message);

                    DispatchMessageToTabs(message);
                }
                catch (Exception ex)
                {
                    Plugin.Log.Error(ex, "Error processing pending message");
                }
            }

            if (toPersist.Count > 0)
            {
                try
                {
                    Store.UpsertMessages(toPersist);
                }
                catch (Exception ex)
                {
                    Plugin.Log.Error(ex, "Error persisting message batch to database");
                }
            }
        }
    }

    public void ClearAllTabs()
    {
        foreach (var tab in Plugin.AllTabs)
            tab.ResetHistoryState();
    }

    public void FilterAllTabs()
    {
        // Reset all tabs so inactive tabs don't hold thousands of messages in RAM,
        // and only load the initial lightweight window for visible tabs right now.
        foreach (var tab in Plugin.AllTabs)
            tab.ResetHistoryState();

        var tabsToLoad = new HashSet<Tab> { Plugin.CurrentTab };
        foreach (var tab in Plugin.Config.Tabs)
        {
            if (tab.PopOut)
                tabsToLoad.Add(tab);
        }

        foreach (var tab in tabsToLoad)
            LoadInitialTabMessages(tab);
    }

    public void FilterAllTabsAsync()
    {
        Task.Run(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                FilterAllTabs();
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "Error in FilterAllTabs");
            }

            Plugin.Log.Debug($"FilterAllTabs took {stopwatch.ElapsedMilliseconds}ms");
        });
    }

    public void EnsureTabLoadedAsync(Tab tab)
    {
        if (tab.InitialLoadDone || tab.IsLoadingHistory || CurrentContentId == 0)
            return;

        tab.IsLoadingHistory = true;
        Task.Run(() =>
        {
            try
            {
                LoadInitialTabMessages(tab);
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, $"Error loading initial messages for tab '{tab.Name}'");
                tab.IsLoadingHistory = false;
            }
        });
    }

    public void LoadOlderMessagesAsync(Tab tab, Guid? anchorMessageId = null, float anchorOffsetFromTop = 0f)
    {
        if (tab.IsLoadingHistory || !tab.HasOlderHistory || CurrentContentId == 0)
            return;

        tab.IsLoadingHistory = true;
        Task.Run(() =>
        {
            try
            {
                DateTimeOffset? since = Plugin.Config.FilterIncludePreviousSessions ? null : Plugin.GameStarted;
                tab.Messages.GetOldestInfo(out var oldestDate, out var boundaryIds);

                var pageSize = Math.Clamp(Plugin.Config.HistoryPageSize, 25, 2000);
                var activeLimit = Math.Max(1, Plugin.Config.InitialMessagesPerTab);
                var maxCap = Math.Max(Plugin.Config.MaxLinesToRender, activeLimit);

                var loaded = Store.GetMessagesForTab(
                    tab,
                    CurrentContentId,
                    since,
                    oldestDate,
                    pageSize,
                    boundaryIds,
                    out var hasMore,
                    out var failedIds);

                if (loaded.Count > 0)
                {
                    tab.AnchorMessageId = anchorMessageId;
                    tab.AnchorOffsetFromTop = anchorOffsetFromTop;
                    tab.Messages.AddSortPrune(loaded, maxCap);
                    tab.HistoryExpanded = tab.Messages.Count > activeLimit;
                }

                tab.HasOlderHistory = hasMore && tab.Messages.Count < maxCap;
                HandleFailedIds(failedIds);
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, $"Error loading older messages for tab '{tab.Name}'");
            }
            finally
            {
                tab.IsLoadingHistory = false;
            }
        });
    }

    private void LoadInitialTabMessages(Tab tab)
    {
        tab.IsLoadingHistory = true;
        try
        {
            var activeLimit = Math.Max(1, Plugin.Config.InitialMessagesPerTab);
            if (CurrentContentId == 0)
            {
                tab.InitialLoadDone = false;
                return;
            }

            if (tab.Messages.Count >= activeLimit)
            {
                tab.InitialLoadDone = true;
                tab.HasOlderHistory = true;
                return;
            }

            DateTimeOffset? since = Plugin.Config.FilterIncludePreviousSessions ? null : Plugin.GameStarted;
            var existingIds = tab.Messages.GetIdSnapshot();
            var loaded = Store.GetMessagesForTab(
                tab,
                CurrentContentId,
                since,
                null,
                activeLimit,
                existingIds,
                out var hasMore,
                out var failedIds);

            var pruned = false;
            if (loaded.Count > 0)
                pruned = tab.Messages.AddSortPrune(loaded, activeLimit);

            tab.HasOlderHistory = hasMore || pruned;
            tab.InitialLoadDone = true;
            HandleFailedIds(failedIds);
        }
        finally
        {
            tab.IsLoadingHistory = false;
        }
    }

    private void HandleFailedIds(List<Guid> failedIds)
    {
        if (failedIds.Count == 0)
            return;

        WrapperUtil.AddNotification(Language.LoadMessages_Error, NotificationType.Error);
        Plugin.Log.Info($"Marking {failedIds.Count} messages as deleted due to parse failures");
        foreach (var msgId in failedIds)
        {
            Plugin.Log.Debug($"Marking message '{msgId}' as deleted due to parse failure");
            Store.DeleteMessage(msgId);
        }
    }

    public (SeString? Sender, SeString? Message) LastMessage = (null, null);
    private void ChatMessage(IChatMessage message)
    {
        LastMessage = (message.Sender, message.Message);

        var pendingMessage = new PendingMessage
        {
            ContentId = 0,
            AccountId = 0,
            LogKind = message.LogKind,
            SourceKind = message.SourceKind,
            TargetKind = message.TargetKind,
            Sender = message.Sender,
            Content = message.Message,
        };

        // Update colour codes at most once per rendered frame to avoid redundant copies during message bursts.
        var frameCount = Plugin.Interface.UiBuilder.FrameCount;
        if (LastGlobalParamRefreshFrame != frameCount)
        {
            LastGlobalParamRefreshFrame = frameCount;
            GlobalParametersCache.Refresh();
        }

        // We delay messages to be handed off to the async processing thread
        // in the next tick, otherwise we can't get the content ID from the hook
        // below.
        PendingSync.Enqueue(pendingMessage);
        LastPendingSync = pendingMessage;
    }

    // This hook is called immediately after receiving a message with the
    // message's content ID. If multiple messages are received in the same tick,
    // this will be called for each message immediately after ChatMessage is
    // called for each message.
    private unsafe void ContentIdResolver(RaptureLogModule* agent, ulong contentId, ulong accountId, int messageIndex, ushort worldId, ushort chatType)
    {
        try
        {
            ContentIdResolverHook?.Original(agent, contentId, accountId, messageIndex, worldId, chatType);
            if (LastPendingSync == null)
                return;

            LastPendingSync.ContentId = contentId;
            LastPendingSync.AccountId = accountId;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error in ContentIdResolver");
        }
    }

    private Message BuildMessage(PendingMessage pendingMessage)
    {
        var chatCode = new ChatCode(pendingMessage.LogKind, pendingMessage.SourceKind, pendingMessage.TargetKind);

        NameFormatting? formatting = null;
        if (pendingMessage.Sender.Payloads.Count > 0)
            formatting = FormatFor(chatCode.Type);

        var senderChunks = new List<Chunk>();
        if (formatting is { IsPresent: true })
        {
            senderChunks.Add(new TextChunk(ChunkSource.None, null, formatting.Before) { FallbackColor = chatCode.Type });
            senderChunks.AddRange(ChunkUtil.ToChunks(pendingMessage.Sender, ChunkSource.Sender, chatCode.Type));
            senderChunks.Add(new TextChunk(ChunkSource.None, null, formatting.After) { FallbackColor = chatCode.Type });
        }

        var contentChunks = ChunkUtil.ToChunks(pendingMessage.Content, ChunkSource.Content, chatCode.Type).ToList();
        return new Message(CurrentContentId, pendingMessage.ContentId, pendingMessage.AccountId, chatCode, senderChunks, contentChunks, pendingMessage.Sender, pendingMessage.Content);
    }

    private void DispatchMessageToTabs(Message message)
    {
        var currentTab = Plugin.CurrentTab;
        var currentTabId = currentTab.Identifier;
        var currentMatches = currentTab.Matches(message);

        void Dispatch(Tab tab)
        {
            var unread = !(tab.UnreadMode == UnreadMode.Unseen && currentTab != tab && currentMatches);
            if (tab.Matches(message))
            {
                tab.AddMessage(message, unread);

                if (tab.Identifier == currentTabId)
                    Plugin.ServerCore.SendNewMessage(message);
            }
        }

        var configTabs = Plugin.Config.Tabs;
        for (var i = 0; i < configTabs.Count; i++)
            Dispatch(configTabs[i]);
        for (var i = 0; i < Plugin.CwlsTabs.Length; i++)
            Dispatch(Plugin.CwlsTabs[i]);
        for (var i = 0; i < Plugin.LsTabs.Length; i++)
            Dispatch(Plugin.LsTabs[i]);
    }

    public class NameFormatting
    {
        public string Before { get; private set; } = string.Empty;
        public string After { get; private set; } = string.Empty;
        public bool IsPresent { get; private set; } = true;

        public static NameFormatting Empty()
        {
            return new NameFormatting { IsPresent = false, };
        }

        public static NameFormatting Of(string before, string after)
        {
            return new NameFormatting
            {
                Before = before,
                After = after,
            };
        }
    }

    private NameFormatting FormatFor(ChatType type)
    {
        if (Formats.TryGetValue(type, out var cached))
            return cached;

        var formats = Sheets.LogKindSheet.GetRow((uint)type).Format.ToList();
        static bool IsStringParam(ReadOnlySePayload payload, byte num)
        {
            if (payload.MacroCode != MacroCode.String)
                return false;

            return payload.TryGetExpression(out var expr1)
                && expr1.TryGetParameterExpression(out var expressionType, out var operand)
                && expressionType == (byte)ExpressionType.LocalString
                && operand.TryGetInt(out var lstrIndex)
                && lstrIndex == num;
        }

        var firstStringParam = formats.FindIndex(payload => IsStringParam(payload, 1));
        var secondStringParam = formats.FindIndex(payload => IsStringParam(payload, 2));

        if (firstStringParam == -1 || secondStringParam == -1)
            return NameFormatting.Empty();

        var before = formats
            .GetRange(0, firstStringParam)
            .Where(payload => payload.Type == ReadOnlySePayloadType.Text)
            .Select(text => Encoding.UTF8.GetString(text.Body.Span));
        var after = formats
            .GetRange(firstStringParam + 1, secondStringParam - firstStringParam)
            .Where(payload => payload.Type == ReadOnlySePayloadType.Text)
            .Select(text => Encoding.UTF8.GetString(text.Body.Span)); // Can't use `ToString()` as it defaults to macro

        var nameFormatting = NameFormatting.Of(string.Join("", before), string.Join("", after));
        Formats[type] = nameFormatting;

        return nameFormatting;
    }

    private class PendingMessage
    {
        public ulong ContentId; // 0 if unknown
        public ulong AccountId; // 0 if unknown
        public XivChatType LogKind;
        public XivChatRelationKind SourceKind;
        public XivChatRelationKind TargetKind;
        public required SeString Sender;
        public required SeString Content;
    }
}
