using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Interface.Style;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;

namespace ChatTwo.Ui.SettingsTabs;

public sealed class ChatLogConfig : ISettingsTab
{
    private readonly Plugin Plugin;
    private Configuration Mutable { get; }

    public string Name => Language.Options_ChatLog_Tab + "###tabs-chatlog";

    public ChatLogConfig(Plugin plugin, Configuration mutable)
    {
        Plugin = plugin;
        Mutable = mutable;
    }

    public void Draw(bool changed)
    {
        using (ImRaii.TextWrapPos(0.0f))
        {
            ImGuiUtil.OptionCheckbox(ref Mutable.KeepInputFocus, Language.Options_KeepInputFocus_Name, Language.Options_KeepInputFocus_Description);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.PlaySounds, Language.Options_PlaySounds_Name, Language.Options_PlaySounds_Description);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.SidebarTabView, Language.Options_SidebarTabView_Name, string.Format(Language.Options_SidebarTabView_Description, Plugin.PluginName));
            if (Mutable.SidebarTabView)
            {
                using var _ = ImRaii.PushIndent();
                ImGuiUtil.OptionCheckbox(ref Mutable.ShowCwlsSidebarGroup, "Show CWLS 1–8 dropdown in sidebar");
                if (Mutable.ShowCwlsSidebarGroup)
                {
                    using var indent2 = ImRaii.PushIndent();
                    ImGuiUtil.OptionCheckbox(ref Mutable.HideEmptyCwlsSlots, "Hide empty CWLS slots");
                    ImGuiUtil.OptionCheckbox(ref Mutable.HighlightUnreadCwls, "Highlight unread CWLS / LS");
                    if (Mutable.HighlightUnreadCwls)
                    {
                        ImGui.SameLine();
                        ImGui.ColorEdit4("##cwls-unread-color", ref Mutable.CwlsUnreadHighlightColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar);
                    }
                }

                ImGuiUtil.OptionCheckbox(ref Mutable.ShowLsSidebarGroup, "Show LS 1–8 dropdown in sidebar");
                if (Mutable.ShowLsSidebarGroup)
                {
                    using var indent2 = ImRaii.PushIndent();
                    ImGuiUtil.OptionCheckbox(ref Mutable.HideEmptyLsSlots, "Hide empty LS slots");
                }
            }
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.ShowNoviceNetwork, Language.Options_ShowNoviceNetwork_Name, Language.Options_ShowNoviceNetwork_Description);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.ShowHideButton, Language.Options_ShowHideButton_Name, Language.Options_ShowHideButton_Description);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.NativeItemTooltips, Language.Options_NativeItemTooltips_Name, string.Format(Language.Options_NativeItemTooltips_Description, Plugin.PluginName));
            ImGui.Spacing();

            if (Mutable.NativeItemTooltips)
            {
                ImGuiUtil.DragFloatVertical(Language.Options_TooltipOffset_Name, Language.Options_TooltipOffset_Desc, ref Mutable.TooltipOffset, 1, 0f, 400f, $"{Mutable.TooltipOffset:N0}px", ImGuiSliderFlags.AlwaysClamp);
                ImGui.Spacing();
            }

            ImGuiUtil.DragFloatVertical(Language.Options_WindowOpacity_Name, ref Mutable.WindowAlpha, .25f, 0f, 100f, $"{Mutable.WindowAlpha:N2}%%", ImGuiSliderFlags.AlwaysClamp);
            ImGui.Spacing();

            if (ImGuiUtil.InputIntVertical("Initial messages per tab", "Recent messages kept in memory per tab during normal use. Older messages stay in SQLite and load on demand.", ref Mutable.InitialMessagesPerTab))
                Mutable.InitialMessagesPerTab = Math.Clamp(Mutable.InitialMessagesPerTab, 25, 2000);
            ImGui.Spacing();

            if (ImGuiUtil.InputIntVertical("History page size", "How many older messages to fetch each time you load more.", ref Mutable.HistoryPageSize))
                Mutable.HistoryPageSize = Math.Clamp(Mutable.HistoryPageSize, 25, 2000);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.AutoLoadHistoryOnScroll, "Auto-load older messages on scroll", "Automatically fetches the next page of history when you scroll to the top.");
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.AutoCollapseHistory, "Auto-collapse older messages", "Trims loaded history back to the initial count when you return to the bottom or switch tabs. Nothing is deleted from the database.");
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.ShowDateDividers, "Show date dividers", "Shows Today / Yesterday / date separators between days in the chat log.");
            ImGui.Spacing();

            if (ImGuiUtil.InputIntVertical(Language.Options_MaxLinesToShow_Name, Language.Options_MaxLinesToShow_Description, ref Mutable.MaxLinesToRender))
                Mutable.MaxLinesToRender = Math.Clamp(Mutable.MaxLinesToRender, 1, 10_000);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.CanMove, Language.Options_CanMove_Name);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.CanResize, Language.Options_CanResize_Name);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.ShowTitleBar, Language.Options_ShowTitleBar_Name);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.ShowPopOutTitleBar, Language.Options_ShowPopOutTitleBar_Name);
            ImGui.Spacing();

            ImGuiUtil.OptionCheckbox(ref Mutable.OverrideStyle, Language.Options_OverrideStyle_Name, Language.Options_OverrideStyle_Name_Desc);
            ImGui.Spacing();

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            ImGui.TextUnformatted(Language.Options_ChatTabForwardKeybind_Name);
            ImGui.SetNextItemWidth(-1);
            ImGuiUtil.KeybindInput("ChatTabForwardKeybind", ref Mutable.ChatTabForward);

            ImGui.TextUnformatted(Language.Options_ChatTabBackwardKeybind_Name);
            ImGui.SetNextItemWidth(-1);
            ImGuiUtil.KeybindInput("ChatTabBackwardKeybind", ref Mutable.ChatTabBackward);

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            ImGui.TextUnformatted(Language.Options_AdjustPosition_Name);
            ImGui.SetNextItemWidth(-1);
            var pos = Plugin.ChatLog.LastWindowPos;
            if (ImGui.DragFloat2($"##{Language.Options_AdjustPosition_Name}", ref pos, 1, 0, float.MaxValue, "%.0fpx"))
                Plugin.ChatLog.Position = pos;
            ImGuiUtil.WarningText(Language.Options_AdjustPosition_Warning);
            ImGui.Spacing();
        }

        if (!Mutable.OverrideStyle)
            return;

        var styles = StyleModel.GetConfiguredStyles();
        if (styles == null)
        {
            ImGui.TextUnformatted(Language.Options_OverrideStyle_NotAvailable);
            ImGui.Spacing();
            return;
        }

        var currentStyle = Mutable.ChosenStyle ?? Language.Options_OverrideStyle_NotSelected;
        using var combo = ImRaii.Combo(Language.Options_OverrideStyleDropdown_Name, currentStyle);
        if (combo)
        {
            foreach (var style in styles)
                if (ImGui.Selectable(style.Name, Mutable.ChosenStyle == style.Name))
                    Mutable.ChosenStyle = style.Name;
        }

        ImGui.Spacing();
    }
}
