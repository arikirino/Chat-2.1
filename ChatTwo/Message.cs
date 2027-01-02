using System.Globalization;
using System.Text.RegularExpressions;
using ChatTwo.Code;
using ChatTwo.Util;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using ChatTwo.GameFunctions.Types;
using Dalamud.Game.Text;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace ChatTwo;

public partial class Message
{
    private static readonly CultureInfo Culture24H = CultureInfo.GetCultureInfo("de-DE");

    public Guid Id { get; } = Guid.NewGuid();
    public ulong Receiver { get; }
    public ulong ContentId { get; set; }
    public ulong AccountId { get; set; } // 0 if not set

    public DateTimeOffset Date { get; }
    public DateTime LocalDateTime { get; }
    public DateTime LocalDate => LocalDateTime.Date;
    public ChatCode Code { get; }
    public List<Chunk> Sender { get; }
    public List<Chunk> Content { get; private set; }

    public SeString SenderSource { get; }
    public SeString ContentSource { get; }

    public int SortCodeV2 { get; }
    public Guid ExtraChatChannel { get; }

    // Not stored in the database:
    public int Hash { get; }

    private string? _timestamp12H;
    private string? _timestamp24H;
    private string? _timestampBracket12H;
    private string? _timestampBracket24H;
    private string? _fullTimestamp;

    public string GetTimestamp(bool use24Hour)
        => use24Hour
            ? _timestamp24H ??= LocalDateTime.ToString("t", Culture24H)
            : _timestamp12H ??= LocalDateTime.ToString("t");

    public string GetBracketedTimestamp(bool use24Hour)
        => use24Hour
            ? _timestampBracket24H ??= $"[{GetTimestamp(true)}] "
            : _timestampBracket12H ??= $"[{GetTimestamp(false)}] ";

    public string GetFullTimestamp()
        => _fullTimestamp ??= LocalDateTime.ToString("F");

    public Message(ulong receiver, ulong contentId, ulong accountId, ChatCode code, List<Chunk> sender, List<Chunk> content, SeString senderSource, SeString contentSource)
    {
        var extraChatChannel = ExtractExtraChatChannel(contentSource);
        Receiver = receiver;
        ContentId = contentId;
        AccountId = accountId;
        Date = DateTimeOffset.UtcNow;
        LocalDateTime = Date.LocalDateTime;
        Code = code;
        Sender = sender;
        Content = CheckMessageContent(content, extraChatChannel);
        SenderSource = senderSource;
        ContentSource = contentSource;
        SortCodeV2 = Code.ToSortCodeV2();
        ExtraChatChannel = extraChatChannel;
        Hash = GenerateHash();

        for (var i = 0; i < sender.Count; i++)
            sender[i].Message = this;
        for (var i = 0; i < Content.Count; i++)
            Content[i].Message = this;
    }

    public Message(Guid id, ulong receiver, ulong contentId, DateTimeOffset date, ChatCode code, List<Chunk> sender, List<Chunk> content, SeString senderSource, SeString contentSource, Guid extraChatChannel)
    {
        Id = id;
        Receiver = receiver;
        ContentId = contentId;
        Date = date;
        LocalDateTime = date.LocalDateTime;
        Code = code;
        Sender = sender;
        // Don't call ReplaceContentURLs here since we're loading the message
        // from the database, and it should already have parsed URL data.
        Content = content;
        SenderSource = senderSource;
        ContentSource = contentSource;
        SortCodeV2 = code.ToSortCodeV2();
        ExtraChatChannel = extraChatChannel;
        Hash = GenerateHash();

        for (var i = 0; i < sender.Count; i++)
            sender[i].Message = this;
        for (var i = 0; i < content.Count; i++)
            content[i].Message = this;
    }

    public static Message FakeMessage(List<Chunk> content, ChatCode code)
    {
        return new Message(0, 0, 0, code, [], content, new SeString(), new SeString());
    }

    public bool Matches(Dictionary<ChatType, (ChatSource Source, ChatSource Target)> channels, bool allExtraChatChannels, HashSet<Guid> extraChatChannels)
    {
        if (ExtraChatChannel != Guid.Empty)
            return allExtraChatChannels || extraChatChannels.Contains(ExtraChatChannel);

        var source = (ChatSource)(1 << (int)Code.Source);
        var target = (ChatSource)(1 << (int)Code.Target);
        return Code.Type.IsGm()
               || channels.TryGetValue(Code.Type, out var sources)
               && (Code.Source is 0 || sources.Source.HasFlag(source) || sources.Target.HasFlag(target));
    }

    public bool MatchTellTarget(TellTarget tellTarget, bool allChannelsFromSender)
    {
        if (!allChannelsFromSender && Code.Type != ChatType.TellIncoming && Code.Type != ChatType.TellOutgoing)
            return false;

        return tellTarget.ContentId == ContentId;
    }

    private int GenerateHash()
    {
        var hc = new HashCode();
        hc.Add(SortCodeV2);
        hc.Add(ExtraChatChannel);

        for (var i = 0; i < Sender.Count; i++)
        {
            switch (Sender[i])
            {
                case TextChunk text:
                    hc.Add(text.Content);
                    break;
                case IconChunk icon:
                    hc.Add((int)icon.Icon);
                    break;
            }
        }

        var keepLinks = Plugin.Config.CollapseKeepUniqueLinks;
        for (var i = 0; i < Content.Count; i++)
        {
            var chunk = Content[i];
            switch (chunk)
            {
                case TextChunk text:
                    hc.Add(text.Content);
                    break;
                case IconChunk icon:
                    hc.Add((int)icon.Icon);
                    break;
            }

            if (keepLinks && chunk.Link != null)
                hc.Add(chunk.Link.GetHashCode());
        }

        return hc.ToHashCode();
    }

    private static Guid ExtractExtraChatChannel(SeString contentSource)
    {
        if (contentSource.Payloads.Count > 0 && contentSource.Payloads[0] is RawPayload raw)
        {
            // this does an encode and clone every time it's accessed, so cache
            var data = raw.Data;
            try
            {
                if (data.Length >= 20 && data[1] == 0x27 && data[2] == 18 && data[3] == 0x20)
                    return new Guid(data.AsSpan(4, 16));
            }
            catch (ArgumentException ex)
            {
                Plugin.Log.Error(ex, "Failed to parse extra chat channel GUID");
                Plugin.Log.Error($"Byte Array: ${string.Join(", ", data[4..^1])}");
                return Guid.Empty;
            }
        }

        return Guid.Empty;
    }

    private List<Chunk> CheckMessageContent(List<Chunk> oldChunks, Guid extraChatChannel)
    {
        var checkForEmotes = (Code.IsPlayerMessage() || extraChatChannel != Guid.Empty) && Plugin.Config.ShowEmotes && EmoteCache.State == EmoteCache.LoadingState.Done;

        // Fast check: if nothing needs splitting, return oldChunks directly with zero extra allocations.
        List<Chunk>? newChunks = null;

        void EnsureList(int upToIndex)
        {
            if (newChunks != null)
                return;

            newChunks = new List<Chunk>(oldChunks.Count + 4);
            for (var k = 0; k < upToIndex; k++)
                newChunks.Add(oldChunks[k]);
        }

        void AddChunkWithMessage(TextChunk chunk)
        {
            if (string.IsNullOrEmpty(chunk.Content))
                return;

            chunk.Message = this;
            newChunks!.Add(chunk);
        }

        var nextIsAutoTranslate = false;
        for (var ci = 0; ci < oldChunks.Count; ci++)
        {
            var chunk = oldChunks[ci];
            if (chunk is not TextChunk text || chunk.Link != null || nextIsAutoTranslate)
            {
                nextIsAutoTranslate = chunk is IconChunk { Icon: BitmapFontIcon.AutoTranslateBegin };
                newChunks?.Add(chunk);
                continue;
            }

            var content = text.Content;
            if (string.IsNullOrEmpty(content))
            {
                newChunks?.Add(chunk);
                continue;
            }

            var span = content.AsSpan();
            var checkUrl = Tokenizer.MightContainUrl(span);
            if (!checkForEmotes && !checkUrl)
            {
                newChunks?.Add(chunk);
                continue;
            }

            // Collect URL matches only when needed (ValueMatch is a zero-allocation struct)
            List<(int Start, int Length)>? urlRanges = null;
            if (checkUrl)
            {
                foreach (var match in Tokenizer.UrlRegex().EnumerateMatches(span))
                {
                    urlRanges ??= new List<(int, int)>(2);
                    urlRanges.Add((match.Index, match.Length));
                }
            }

            if (!checkForEmotes && urlRanges == null)
            {
                newChunks?.Add(chunk);
                continue;
            }

            var chunkModified = false;
            var sentenceStart = 0;
            var urlIdx = 0;
            var pos = 0;
            var len = span.Length;

            while (pos < len)
            {
                // Advance past any URL ranges already behind pos
                while (urlRanges != null && urlIdx < urlRanges.Count && urlRanges[urlIdx].Start < pos)
                    urlIdx++;

                if (urlRanges != null && urlIdx < urlRanges.Count && urlRanges[urlIdx].Start == pos)
                {
                    var (uStart, uLen) = urlRanges[urlIdx++];
                    EnsureList(ci);
                    chunkModified = true;

                    if (uStart > sentenceStart)
                        AddChunkWithMessage(text.NewWithStyle(chunk.Source, chunk.Link, content.Substring(sentenceStart, uStart - sentenceStart)));

                    var urlStr = content.Substring(uStart, uLen);
                    try
                    {
                        AddChunkWithMessage(text.NewWithStyle(chunk.Source, UriPayload.ResolveUri(urlStr), urlStr));
                    }
                    catch (UriFormatException)
                    {
                        AddChunkWithMessage(text.NewWithStyle(chunk.Source, chunk.Link, urlStr));
                        Plugin.Log.Debug($"Invalid URL accepted by Regex but failed URI parsing: '{urlStr}'");
                    }

                    pos = uStart + uLen;
                    sentenceStart = pos;
                    continue;
                }

                if (checkForEmotes && Tokenizer.IsWordChar(span[pos]))
                {
                    var wordStart = pos;
                    var nextUrlStart = urlRanges != null && urlIdx < urlRanges.Count ? urlRanges[urlIdx].Start : len;
                    while (pos < nextUrlStart && Tokenizer.IsWordChar(span[pos]))
                        pos++;

                    var wordSpan = span.Slice(wordStart, pos - wordStart);
                    if (EmoteCache.Exists(wordSpan))
                    {
                        var wordStr = wordSpan.ToString();
                        if (!Plugin.Config.BlockedEmotes.Contains(wordStr))
                        {
                            EnsureList(ci);
                            chunkModified = true;

                            if (wordStart > sentenceStart)
                                AddChunkWithMessage(text.NewWithStyle(chunk, content.Substring(sentenceStart, wordStart - sentenceStart)));

                            AddChunkWithMessage(new TextChunk(chunk.Source, EmotePayload.ResolveEmote(wordStr), wordStr) { FallbackColor = text.FallbackColor });
                            sentenceStart = pos;
                        }
                    }

                    continue;
                }

                pos++;
            }

            if (chunkModified)
            {
                if (sentenceStart < len)
                    AddChunkWithMessage(text.NewWithStyle(chunk, content.Substring(sentenceStart)));
            }
            else
            {
                newChunks?.Add(chunk);
            }
        }

        return newChunks ?? oldChunks;
    }

    public unsafe void DecodeTextParam()
    {
        var newChunks = new List<Chunk>();
        void AddChunkWithMessage(TextChunk chunk)
        {
            if (string.IsNullOrEmpty(chunk.Content))
                return;

            chunk.Message = this;
            newChunks.Add(chunk);
        }

        foreach (var chunk in Content)
        {
            // Use as is if it's not a text chunk or it already has a payload.
            if (chunk is not TextChunk text || chunk.Link != null)
            {
                // No need to call AddChunkWithMessage here since the chunk
                // already has the Message field set.
                newChunks.Add(chunk);
                continue;
            }

            var splits = TextParamRegex().Split(text.Content);
            if (splits.Length == 1)
            {
                newChunks.Add(chunk);
                continue;
            }

            var nextIsMatch = false;
            foreach (var split in splits)
            {
                if (split == "" || !nextIsMatch)
                {
                    nextIsMatch = true;
                    AddChunkWithMessage(text.NewWithStyle(chunk.Source, chunk.Link, split));
                    continue;
                }

                nextIsMatch = false;
                try
                {
                    if (split == "<item>")
                    {
                        var agentChat = AgentChatLog.Instance();
                        var item = agentChat->LinkedItem;

                        if (item.ItemId == 0)
                        {
                            AddChunkWithMessage(text.NewWithStyle(chunk.Source, chunk.Link, split));
                            continue;
                        }

                        var kind = item.ItemId switch
                        {
                            < 500_000 => ItemKind.Normal,
                            < 1_000_000 => ItemKind.Collectible,
                            < 2_000_000 => ItemKind.Hq,
                            _ => ItemKind.EventItem
                        };

                        var name = kind != ItemKind.EventItem
                            ? Sheets.ItemSheet.GetRow(item.ItemId).Name.ToString()
                            : Sheets.EventItemSheet.GetRow(item.ItemId).Name.ToString();

                        var link = new ItemPayload(item.ItemId, kind, $"{SeIconChar.LinkMarker.ToIconChar()}{name}");
                        AddChunkWithMessage(text.NewWithStyle(chunk.Source, link, link.DisplayName ?? "Unknown"));
                    }
                    else if (split == "<status>")
                    {
                        var statusId = AgentChatLog.Instance()->ContextStatusId;
                        if (statusId == 0 || !Sheets.StatusSheet.TryGetRow(statusId, out var statusRow))
                        {
                            AddChunkWithMessage(text.NewWithStyle(chunk.Source, chunk.Link, split));
                            continue;
                        }

                        var nameValue = statusRow.Name.ToString();
                        var content = statusRow.StatusCategory switch
                        {
                            1 => $"{SeIconChar.Buff.ToIconString()}{nameValue}",
                            2 => $"{SeIconChar.Debuff.ToIconString()}{nameValue}",
                            _ => nameValue
                        };

                        var link = new StatusPayload(statusId);
                        AddChunkWithMessage(text.NewWithStyle(chunk.Source, link, content));
                    }
                    else if (split == "<flag>")
                    {
                        var agentMap = AgentMap.Instance();
                        if (agentMap->FlagMarkerCount == 0)
                        {
                            AddChunkWithMessage(text.NewWithStyle(chunk.Source, chunk.Link, split));
                            continue;
                        }

                        var mapCoords = agentMap->FlagMapMarkers[0];
                        var rawX = (int)(MathF.Round(mapCoords.XFloat, 3, MidpointRounding.AwayFromZero) * 1000);
                        var rawY = (int)(MathF.Round(mapCoords.YFloat, 3, MidpointRounding.AwayFromZero) * 1000);

                        var link = new MapLinkPayload(mapCoords.TerritoryId, mapCoords.MapId, rawX, rawY);
                        AddChunkWithMessage(text.NewWithStyle(chunk.Source, link, $"{SeIconChar.LinkMarker.ToIconChar()}{link.PlaceName} {link.CoordinateString}"));
                    }

                }
                catch (Exception)
                {
                    AddChunkWithMessage(text.NewWithStyle(chunk.Source, chunk.Link, split));
                    Plugin.Log.Debug($"Failed to parse the text param: '{split}'");
                }
            }
        }

        Content = newChunks;
    }

    [GeneratedRegex("(<item>|<flag>|<status>)")]
    private static partial Regex TextParamRegex();
}
