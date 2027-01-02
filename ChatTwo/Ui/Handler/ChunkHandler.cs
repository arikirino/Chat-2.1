using System.Numerics;
using ChatTwo.Code;
using ChatTwo.Util;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace ChatTwo.Ui.Handler;

public class ChunkHandler
{
    private readonly Plugin Plugin;

    public ChunkHandler(Plugin plugin)
    {
        Plugin = plugin;
    }

    public void DrawChunks(IReadOnlyList<Chunk> chunks, bool wrap = true, PayloadHandler? handler = null, float lineWidth = 0f, bool pushItemSpacing = true)
    {
        using var style = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, Vector2.Zero, pushItemSpacing);

        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            if (chunk is TextChunk text && string.IsNullOrEmpty(text.Content))
                continue;

            DrawChunk(chunk, wrap, handler, lineWidth);

            if (i < chunks.Count - 1)
            {
                ImGui.SameLine();
            }
            else if (chunk.Link is EmotePayload && Plugin.Config.ShowEmotes)
            {
                // Emote payloads seem to not automatically put newlines, which
                // is an issue when modern mode is disabled.
                ImGui.SameLine();
                // Use default ImGui behavior for newlines.
                ImGui.TextUnformatted("");
            }
        }
    }

    public void DrawIcon(Chunk chunk, IconChunk icon, PayloadHandler? handler)
    {
        if (!IconUtil.GfdFileView.TryGetEntry((uint) icon.Icon, out var entry))
            return;

        var iconTexture = IconUtil.GetFontIconTexture().GetWrapOrDefault();
        if (iconTexture == null)
            return;

        var invTexW = 2f / iconTexture.Width;
        var invTexH = 2f / iconTexture.Height;

        var sizeRatio = FontManager.GetFontSize() / entry.Height * ImGuiHelpers.GlobalScale;
        var size = new Vector2(entry.Width * sizeRatio, entry.Height * sizeRatio);

        var uv0 = new Vector2(entry.Left * invTexW, (entry.Top + 170) * invTexH);
        var uv1 = new Vector2((entry.Left + entry.Width) * invTexW, (entry.Top + entry.Height + 170) * invTexH);

        ImGui.Image(iconTexture.Handle, size, uv0, uv1);
        ImGuiUtil.PostPayload(chunk, handler);
    }

    public void DrawChunk(Chunk chunk, bool wrap = true, PayloadHandler? handler = null, float lineWidth = 0f)
    {
        if (chunk is IconChunk icon)
        {
            DrawIcon(chunk, icon, handler);
            return;
        }

        if (chunk is not TextChunk text)
            return;

        if (chunk.Link is EmotePayload emotePayload && Plugin.Config.ShowEmotes)
        {
            var emoteSize = ImGui.CalcTextSize("W");
            emoteSize = emoteSize with { Y = emoteSize.X } * 1.5f;

            // TextWrap doesn't work for emotes, so we have to wrap them manually
            if (ImGui.GetContentRegionAvail().X < emoteSize.X)
                ImGui.NewLine();

            // We only draw a dummy if it is still loading, in the case it failed we draw the actual name
            var image = EmoteCache.GetEmote(emotePayload.Code);
            if (image is { Failed: false })
            {
                if (image.IsLoaded)
                    image.Draw(emoteSize);
                else
                    ImGui.Dummy(emoteSize);

                if (ImGui.IsItemHovered())
                    ImGuiUtil.Tooltip(emotePayload.Code);

                return;
            }
        }

        uint abgrColor = 0;
        var hasColor = false;
        if (text.Foreground.HasValue)
        {
            abgrColor = ColourUtil.RgbaToAbgr(text.Foreground.Value);
            hasColor = true;
        }
        else if (text.Color.HasValue)
        {
            abgrColor = ColourUtil.Vector4ToAbgr(text.Color.Value);
            hasColor = true;
        }
        else if (text.FallbackColor.HasValue)
        {
            var type = text.FallbackColor.Value;
            var rgba = Plugin.Config.ChatColours.TryGetValue(type, out var col)
                ? col
                : type.DefaultColor();
            if (rgba.HasValue)
            {
                abgrColor = ColourUtil.RgbaToAbgr(rgba.Value);
                hasColor = true;
            }
        }

        using var pushedColor = ImRaii.PushColor(ImGuiCol.Text, abgrColor, hasColor);

        Dalamud.Interface.ManagedFontAtlas.IFontHandle? italicFont = null;
        if (text.Italic)
        {
            italicFont = Plugin.Config.FontsEnabled && Plugin.FontManager.ItalicFont != null
                ? Plugin.FontManager.ItalicFont
                : Plugin.FontManager.AxisItalic;
            italicFont.Push();
        }

        // Check for contains here as sometimes there are multiple
        // TextChunks with the same PlayerPayload but only one has the name.
        // E.g. party chat with cross world players adds extra chunks.
        //
        // Note: This has been null before, I'm guessing due to some issues with
        // other plugins. New TextChunks will now enforce empty string in ctor,
        // but old ones may still be null.
        // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
        var content = text.Content ?? "";
        var modified = false;
        if (PlayerUtil.ScreenshotMode)
        {
            var original = content;
            if (chunk.Link is PlayerPayload playerPayload)
                content = PlayerUtil.HidePlayerInString(content, playerPayload.PlayerName, playerPayload.World.RowId);
            else if (Plugin.PlayerState.IsLoaded)
                content = PlayerUtil.HidePlayerInString(content, Plugin.PlayerState.CharacterName, Plugin.PlayerState.HomeWorld.RowId);
            modified = !ReferenceEquals(content, original);
        }

        if (wrap)
        {
            if (modified)
                ImGuiUtil.WrapText(content, chunk, handler, Plugin.DefaultText, lineWidth);
            else
                ImGuiUtil.WrapUtf8(text.GetUtf8Bytes(), chunk, handler, Plugin.DefaultText, lineWidth);
        }
        else
        {
            ImGui.TextUnformatted(content);
            ImGuiUtil.PostPayload(chunk, handler);
        }

        italicFont?.Pop();
    }
}