using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using ChatTwo.Http;
using ChatTwo.Ipc;
using ChatTwo.Resources;
using ChatTwo.Ui;
using ChatTwo.Ui.ChatLog;
using ChatTwo.Util;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using FFXIVClientStructs.FFXIV.Client.Enums;

namespace ChatTwo;

// ReSharper disable once ClassNeverInstantiated.Global
public sealed class Plugin : IDalamudPlugin
{
    public const string PluginName = "Chat 2.1";

    [PluginService] public static IPluginLog Log { get; private set; } = null!;
    [PluginService] public static IDalamudPluginInterface Interface { get; private set; } = null!;
    [PluginService] public static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] public static IClientState ClientState { get; private set; } = null!;
    [PluginService] public static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] public static ICondition Condition { get; private set; } = null!;
    [PluginService] public static IDataManager DataManager { get; private set; } = null!;
    [PluginService] public static IFramework Framework { get; private set; } = null!;
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;
    [PluginService] public static IKeyState KeyState { get; private set; } = null!;
    [PluginService] public static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] public static IPartyList PartyList { get; private set; } = null!;
    [PluginService] public static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] public static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] public static IGameInteropProvider GameInteropProvider { get; private set; } = null!;
    [PluginService] public static IGameConfig GameConfig { get; private set; } = null!;
    [PluginService] public static INotificationManager Notification { get; private set; } = null!;
    [PluginService] public static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] public static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] public static ISeStringEvaluator Evaluator { get; private set; } = null!;

    public static Configuration Config = null!;
    public static FileDialogManager FileDialogManager { get; private set; } = null!;

    public readonly WindowSystem WindowSystem = new(PluginName);
    public SettingsWindow SettingsWindow { get; }
    public ChatLog ChatLog { get; }
    public DbViewer DbViewer { get; }
    public InputPreview InputPreview { get; }
    public CommandHelpWindow CommandHelpWindow { get; }
    public SeStringDebugger SeStringDebugger { get; }
    public DebuggerWindow DebuggerWindow { get; }

    public Commands Commands { get; }
    public GameFunctions.GameFunctions Functions { get; }
    public MessageManager MessageManager { get; }
    public IpcManager Ipc { get; }
    public ExtraChat ExtraChat { get; }
    public TypingIpc TypingIpc { get; }
    public FontManager FontManager { get; }

    public readonly ServerCore ServerCore;

    public int DeferredSaveFrames = -1;

    public DateTime GameStarted { get; }

    public Vector4 DefaultText = Vector4.Zero;

    // Tab management needs to happen outside the chatlog window class for access reasons
    public int LastTab { get; set; }
    public int? WantedTab { get; set; }
    public int? ActiveCwlsTab { get; set; }
    public int? WantedCwlsTab { get; set; }
    public int? ActiveLsTab { get; set; }
    public int? WantedLsTab { get; set; }
    public Tab[] CwlsTabs { get; }
    public Tab[] LsTabs { get; }
    public IEnumerable<Tab> AllTabs => Config.Tabs.Concat(CwlsTabs).Concat(LsTabs);

    public Tab CurrentTab
    {
        get
        {
            if (ActiveCwlsTab is >= 0 and < 8)
                return CwlsTabs[ActiveCwlsTab.Value];

            if (ActiveLsTab is >= 0 and < 8)
                return LsTabs[ActiveLsTab.Value];

            var i = LastTab;
            return i > -1 && i < Config.Tabs.Count ? Config.Tabs[i] : new Tab();
        }
    }

    private static Tab[] CreateCwlsTabs()
    {
        Code.ChatType[] cwlsChatTypes =
        [
            Code.ChatType.CrossLinkshell1,
            Code.ChatType.CrossLinkshell2,
            Code.ChatType.CrossLinkshell3,
            Code.ChatType.CrossLinkshell4,
            Code.ChatType.CrossLinkshell5,
            Code.ChatType.CrossLinkshell6,
            Code.ChatType.CrossLinkshell7,
            Code.ChatType.CrossLinkshell8,
        ];

        var tabs = new Tab[8];
        for (var i = 0; i < 8; i++)
        {
            tabs[i] = new Tab
            {
                Name = $"CWLS {i + 1}",
                SelectedChannels = new Dictionary<Code.ChatType, (Code.ChatSource, Code.ChatSource)>
                {
                    [cwlsChatTypes[i]] = (Code.ChatSourceExt.All, Code.ChatSourceExt.All),
                },
                Channel = Code.InputChannel.CrossLinkshell1 + (uint)i,
                UnreadMode = UnreadMode.All,
            };
        }

        return tabs;
    }

    private static Tab[] CreateLsTabs()
    {
        var tabs = new Tab[8];
        for (var i = 0; i < 8; i++)
        {
            tabs[i] = new Tab
            {
                Name = $"LS {i + 1}",
                SelectedChannels = new Dictionary<Code.ChatType, (Code.ChatSource, Code.ChatSource)>
                {
                    [(Code.ChatType)((int)Code.ChatType.Linkshell1 + i)] = (Code.ChatSourceExt.All, Code.ChatSourceExt.All),
                },
                Channel = Code.InputChannel.Linkshell1 + (uint)i,
                UnreadMode = UnreadMode.All,
            };
        }

        return tabs;
    }

    public Plugin()
    {
        try
        {
            GameStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime();

            // Automatically import settings from original Chat 2 on first launch (or upgrade from 1.42.x)
            ChatTwoImporter.TryImportConfigFile(overwrite: false);
            Config = Interface.GetPluginConfig() as Configuration ?? new Configuration();
            if (!Config.ImportedFromChatTwo && ChatTwoImporter.TryImportConfigFile(overwrite: true))
                Config = Interface.GetPluginConfig() as Configuration ?? new Configuration();

            if (Config.Tabs.Count == 0)
                Config.Tabs.Add(TabsUtil.VanillaGeneral);

            CwlsTabs = CreateCwlsTabs();
            LsTabs = CreateLsTabs();

            LanguageChanged(Interface.UiLanguage);
            ImGuiUtil.Initialize(this);

            FileDialogManager = new FileDialogManager();

            // This is called by followup functions if the player is already logged in
            ServerCore = new ServerCore(this);

            Commands = new Commands();
            Functions = new GameFunctions.GameFunctions(this);
            Ipc = new IpcManager();
            TypingIpc = new TypingIpc(this);
            ExtraChat = new ExtraChat();
            FontManager = new FontManager();

            // Automatically import database from original Chat 2 before opening store
            if (!Config.ImportedFromChatTwo)
                ChatTwoImporter.TryImportDatabaseFile(MessageManager.DatabasePath(), overwrite: false);

            MessageManager = new MessageManager(this); // Does it require UI?

            if (!Config.ImportedFromChatTwo)
            {
                try
                {
                    var chatTwoDb = ChatTwoImporter.GetChatTwoDatabasePath();
                    if (chatTwoDb != null && File.Exists(chatTwoDb) && MessageManager.Store.MessageCount() == 0)
                    {
                        var imported = MessageManager.Store.ImportFromDatabase(chatTwoDb);
                        Log.Information($"Merged {imported} messages from Chat 2 database");
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to merge Chat 2 database on first run");
                }

                Config.ImportedFromChatTwo = true;
                SaveConfig();
            }

            ChatLog = new ChatLog(this);
            SettingsWindow = new SettingsWindow(this);
            DbViewer = new DbViewer(this);
            InputPreview = new InputPreview(ChatLog.InputHandler);
            CommandHelpWindow = new CommandHelpWindow(ChatLog);
            SeStringDebugger = new SeStringDebugger(this);
            DebuggerWindow = new DebuggerWindow(this);

            WindowSystem.AddWindow(ChatLog);
            WindowSystem.AddWindow(SettingsWindow);
            WindowSystem.AddWindow(DbViewer);
            WindowSystem.AddWindow(InputPreview);
            WindowSystem.AddWindow(CommandHelpWindow);
            WindowSystem.AddWindow(SeStringDebugger);
            WindowSystem.AddWindow(DebuggerWindow);

            FontManager.BuildFonts();

            Interface.UiBuilder.DisableCutsceneUiHide = true;
            Interface.UiBuilder.DisableGposeUiHide = true;

            // let all the other components register, then initialize commands
            Commands.Initialise();

            if (Interface.Reason is not PluginLoadReason.Boot)
                MessageManager.FilterAllTabsAsync();

            Framework.Update += FrameworkUpdate;
            Interface.UiBuilder.Draw += Draw;
            Interface.LanguageChanged += LanguageChanged;

            if (Config.ShowEmotes)
                Task.Run(EmoteCache.LoadData);

            #if !DEBUG
            // Avoid 300ms hitch when sending first message by preloading the
            // auto-translate cache. Don't do this in debug because it makes
            // profiling difficult.
            AutoTranslate.PreloadCache();
            #endif

            // Automatically start the webserver if requested
            if (Config is { WebinterfaceEnabled: true, WebinterfaceAutoStart: true })
            {
                Task.Run(() =>
                {
                    ServerCore.Start();
                    ServerCore.Run();
                });
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Plugin load threw an error, turning off plugin");
            Dispose();

            // Re-throw the exception to fail the plugin load.
            throw;
        }
    }

    // Suppressing this warning because Dispose() is called in Plugin() if the
    // load fails, so some values may not be initialized.
    [SuppressMessage("ReSharper", "ConditionalAccessQualifierIsNonNullableAccordingToAPIContract")]
    public void Dispose()
    {
        Interface.LanguageChanged -= LanguageChanged;
        Interface.UiBuilder.Draw -= Draw;
        Framework.Update -= FrameworkUpdate;
        GameFunctions.GameFunctions.SetChatInteractable(true);

        WindowSystem?.RemoveAllWindows();
        ChatLog?.Dispose();
        DbViewer?.Dispose();
        InputPreview?.Dispose();
        SettingsWindow?.Dispose();
        DebuggerWindow?.Dispose();
        SeStringDebugger?.Dispose();

        TypingIpc?.Dispose();
        ExtraChat?.Dispose();
        Ipc?.Dispose();
        MessageManager?.DisposeAsync().AsTask().Wait();
        Functions?.Dispose();
        Commands?.Dispose();

        EmoteCache.Dispose();
        ServerCore?.DisposeAsync().AsTask().Wait();
    }

    private void Draw()
    {
        ChatLog.BeginFrame();

        if (Config.HideInLoadingScreens && Condition[ConditionFlag.BetweenAreas])
        {
            ChatLog.FinalizeFrame();
            TypingIpc.Update();
            return;
        }

        ChatLog.IsHidden = HideStateHelper.HideStateCheck(ChatLog, Config.HideInBattle, Config.HideDuringCutscenes, Config.HideWhenNotLoggedIn, ChatLog.InputHandler.Activate);

        Interface.UiBuilder.DisableUserUiHide = !Config.HideWhenUiHidden;
        DefaultText = ImGui.GetStyle().Colors[(int)ImGuiCol.Text];

        using ((Config.FontsEnabled ? FontManager.RegularFont : FontManager.Axis).Push())
            WindowSystem.Draw();

        ChatLog.FinalizeFrame();
        TypingIpc.Update();

        FileDialogManager.Draw();
    }

    public void SaveConfig()
    {
        Interface.SavePluginConfig(Config);
    }

    public void LanguageChanged(string langCode)
    {
        var info = Config.LanguageOverride is LanguageOverride.None
            ? new CultureInfo(langCode)
            : new CultureInfo(Config.LanguageOverride.Code());

        Language.Culture = info;
    }

    private static readonly string[] ChatAddonNames =
    [
        "ChatLog",
        "ChatLogPanel_0",
        "ChatLogPanel_1",
        "ChatLogPanel_2",
        "ChatLogPanel_3",
    ];

    private static uint _cachedTerritoryType = uint.MaxValue;
    private static bool _cachedInKeyboundBrawler;

    private void FrameworkUpdate(IFramework framework)
    {
        if (DeferredSaveFrames >= 0 && DeferredSaveFrames-- == 0)
            SaveConfig();

        if (!Config.HideChat)
            return;

        for (var i = 0; i < ChatAddonNames.Length; i++)
            GameFunctions.GameFunctions.HideAddonIfVisible(ChatAddonNames[i]);
    }

    public static bool InBattle => Condition[ConditionFlag.InCombat];
    public static bool GposeActive => Condition[ConditionFlag.WatchingCutscene];
    public static bool CutsceneActive => Condition[ConditionFlag.OccupiedInCutSceneEvent] || Condition[ConditionFlag.WatchingCutscene78];

    public static bool InKeyboundBrawler
    {
        get
        {
            var territory = ClientState.TerritoryType;
            if (territory != _cachedTerritoryType)
            {
                _cachedTerritoryType = territory;
                _cachedInKeyboundBrawler = Sheets.TerritorySheet.TryGetRow(territory, out var territoryType)
                                           && territoryType.TerritoryIntendedUse.RowId == (uint)TerritoryIntendedUse.KeyboundBrawler;
            }

            return _cachedInKeyboundBrawler;
        }
    }
}
