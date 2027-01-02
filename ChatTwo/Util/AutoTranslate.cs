using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dalamud.Game;
using Dalamud.Utility;
using Lumina.Excel;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;
using Pidgin;

using static Pidgin.Parser;
using static Pidgin.Parser<char>;

namespace ChatTwo.Util;

public static class AutoTranslate
{
    private static readonly Dictionary<ClientLanguage, List<AutoTranslateEntry>> Entries = new();
    private static readonly HashSet<(uint, uint)> ValidEntries = [];

    private static Parser<char, (string name, Maybe<IEnumerable<ISelectorPart>> selector)> Parser()
    {
        var sheetName = Any
            .AtLeastOnceUntil(Lookahead(Char('[').IgnoreResult().Or(End)))
            .Select(string.Concat)
            .Labelled("sheetName");
        var numPair = Map(ISelectorPart (first, second) =>
                    new IndexRange(uint.Parse(string.Concat(first)), uint.Parse(string.Concat(second))),
                Digit.AtLeastOnce().Before(Char('-')),
                Digit.AtLeastOnce())
            .Labelled("numPair");
        var singleRow = Digit
            .AtLeastOnce()
            .Select(string.Concat)
            .Select(ISelectorPart (num) => new SingleRow(uint.Parse(num)));
        var column = String("col-")
            .Then(Digit.AtLeastOnce())
            .Select(string.Concat)
            .Select(ISelectorPart (num) => new ColumnSpecifier(uint.Parse(num)));
        var noun = String("noun")
            .Select(ISelectorPart (_) => new NounMarker());
        var selectorItems = OneOf(Try(numPair), singleRow, column, noun)
            .Separated(Char(','))
            .Labelled("selectorItems");
        var selector = selectorItems
            .Between(Char('['), Char(']'))
            .Labelled("selector");
        return Map((name, sel) => (name, sel), sheetName, selector.Optional());
    }

    /// <summary>
    /// Preloads auto-translate entries into the cache for the current game
    /// language. Without this, the first message will take a long time to send
    /// (which causes a hitch in the main thread).
    ///
    /// This spawns a new thread.
    /// </summary>
    public static void PreloadCache()
    {
        new Thread(() =>
        {
            var sw = Stopwatch.StartNew();
            AllEntries();
            Plugin.Log.Debug($"Warming up auto-translate took {sw.ElapsedMilliseconds}ms");
        }).Start();
    }

    private static List<AutoTranslateEntry> AllEntries()
    {
        if (Entries.TryGetValue(Plugin.DataManager.Language, out var entries))
            return entries;

        var shouldAdd = ValidEntries.Count == 0;

        var parser = Parser();
        var list = new List<AutoTranslateEntry>();
        foreach (var row in Sheets.CompletionSheet)
        {
            var lookup = string.Concat(row.LookupTable.Select(p => p.Type == ReadOnlySePayloadType.Text ? Encoding.UTF8.GetString(p.Body.Span) : p.MacroCode == MacroCode.Num && p.TryGetExpression(out var num) && num.TryGetInt(out var val) ? val.ToString(CultureInfo.InvariantCulture) : ",,,unexpected macro code,,,"));
            try
            {
                if (lookup is not ("" or "@"))
                {
                    // SE added whitespace to the newest additions, but ParseOrThrow doesn't see them as valid
                    lookup = lookup.Replace(" ", "");

                    var (sheetName, selector) = parser.ParseOrThrow(lookup);
                    var sheet = Plugin.DataManager.Excel.GetSheet<RawRow>(name: sheetName);

                    var columns = new List<int>();
                    var rows = new List<Range>();
                    if (selector.HasValue)
                    {
                        columns.Clear();
                        rows.Clear();
                        foreach (var part in selector.Value)
                        {
                            switch (part)
                            {
                                case IndexRange range:
                                {
                                    var start = (int)range.Start;
                                    var end   = (int)(range.End + 1);
                                    rows.Add(start..end);
                                    break;
                                }
                                case SingleRow single:
                                {
                                    var idx = (int)single.Row;
                                    rows.Add(idx..(idx + 1));
                                    break;
                                }
                                case ColumnSpecifier col:
                                    columns.Add((int)col.Column);
                                    break;
                            }
                        }
                    }

                    if (columns.Count == 0)
                        columns.Add(0);

                    if (rows.Count == 0)
                        // We can't use an "index from end" (like `^0`) here because
                        // we're iterating over integers, not an array directly.
                        // Previously, we were setting `0..^0` which caused these
                        // sheets to be completely skipped due to this bug.
                        // See below.
                        rows.Add(..Index.FromStart((int)sheet.GetRowAt(sheet.Count - 1).RowId + 1));

                    foreach (var range in rows)
                    {
                        // We iterate over the range by numerical values here, so
                        // we can't use an "index from end" otherwise nothing will
                        // happen.
                        // See above.
                        for (var i = range.Start.Value; i < range.End.Value; i++)
                        {
                            if (!sheet.TryGetRow((uint)i, out var rowParser))
                                continue;

                            foreach (var col in columns)
                            {
                                var rawName = rowParser.ReadStringColumn(col);
                                if (!rawName.IsEmpty)
                                {
                                    list.Add(new AutoTranslateEntry(row.Group, (uint)i, rawName.ToString(), string.Empty));

                                    if (shouldAdd)
                                        ValidEntries.Add((row.Group, (uint)i));
                                }
                            }
                        }
                    }
                }
                else if (lookup is not "@")
                {
                    if (row.Text.IsEmpty)
                        continue;

                    list.Add(new AutoTranslateEntry(row.Group, row.RowId, row.Text.ToString(), row.GroupTitle.ToString()));

                    if (shouldAdd)
                        ValidEntries.Add((row.Group, row.RowId));
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, $"failed to translate: {lookup}");
            }
        }

        Entries[Plugin.DataManager.Language] = list;
        return list;
    }

    public static List<AutoTranslateEntry> Matching(string prefix, bool sort)
    {
        var wholeMatches = new List<AutoTranslateEntry>();
        var prefixMatches = new List<AutoTranslateEntry>();
        var otherMatches = new List<AutoTranslateEntry>();
        foreach (var entry in AllEntries())
        {
            if (entry.Text.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            {
                wholeMatches.Add(entry);
            }
            else if (entry.Text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                prefixMatches.Add(entry);
            }
            else if (entry.Text.Contains(prefix, StringComparison.OrdinalIgnoreCase))
            {
                otherMatches.Add(entry);
            }
            else if (entry.Title.Length > 0)
            {
                if (entry.Title.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                    wholeMatches.Add(entry);
                else if (entry.Title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    prefixMatches.Add(entry);
                else if (entry.Title.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                    otherMatches.Add(entry);
            }
        }

        if (sort)
        {
            return wholeMatches.OrderBy(entry => entry.Text, StringComparer.OrdinalIgnoreCase)
                .Concat(prefixMatches.OrderBy(entry => entry.Text, StringComparer.OrdinalIgnoreCase))
                .Concat(otherMatches.OrderBy(entry => entry.Text, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }

        return wholeMatches
            .Concat(prefixMatches)
            .Concat(otherMatches)
            .ToList();
    }

    public static void ReplaceWithPayload(ref byte[] bytes)
    {
        ReadOnlySpan<byte> search = "<at:"u8;
        if (bytes.Length <= search.Length)
            return;

        // Fast exit when there are no auto-translate markers at all
        var firstIdx = bytes.AsSpan().IndexOf(search);
        if (firstIdx < 0)
            return;

        // populate the list of valid entries
        if (ValidEntries.Count == 0)
            AllEntries();

        var output = new List<byte>(bytes.Length);
        var pos = 0;
        var searchPos = firstIdx;

        while (searchPos >= 0)
        {
            var closeIdx = Array.IndexOf(bytes, (byte)'>', searchPos + search.Length);
            if (closeIdx < 0)
                break;

            var tagSpan = bytes.AsSpan(searchPos + search.Length, closeIdx - (searchPos + search.Length));
            var commaIdx = tagSpan.IndexOf((byte)',');
            if (commaIdx > 0
                && System.Buffers.Text.Utf8Parser.TryParse(tagSpan[..commaIdx], out uint group, out var gConsumed) && gConsumed == commaIdx
                && System.Buffers.Text.Utf8Parser.TryParse(tagSpan[(commaIdx + 1)..], out uint key, out var kConsumed) && kConsumed == tagSpan.Length - commaIdx - 1)
            {
                // Copy bytes preceding this tag
                if (searchPos > pos)
                    output.AddRange(bytes.AsSpan(pos, searchPos - pos));

                if (ValidEntries.Contains((group, key)))
                    output.AddRange(CreateFixedTranslation(group, key));

                pos = closeIdx + 1;
                searchPos = pos < bytes.Length ? bytes.AsSpan(pos).IndexOf(search) : -1;
                if (searchPos >= 0)
                    searchPos += pos;
            }
            else
            {
                var nextStart = searchPos + search.Length;
                searchPos = nextStart < bytes.Length ? bytes.AsSpan(nextStart).IndexOf(search) : -1;
                if (searchPos >= 0)
                    searchPos += nextStart;
            }
        }

        if (pos == 0)
            return;

        if (pos < bytes.Length)
            output.AddRange(bytes.AsSpan(pos));

        bytes = output.ToArray();
    }

    public static bool StartsWithCommand(ref byte[] bytes)
    {
        var search = "<at:"u8;
        if (bytes.Length <= search.Length)
            return false;

        // populate the list of valid entries
        if (ValidEntries.Count == 0)
            AllEntries();

        for (var i = 0; i < search.Length; i++)
        {
            if (bytes[i] != search[i])
                return false;
        }

        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != '>')
                continue;

            var tag = Encoding.UTF8.GetString(bytes[..(i + 1)]);
            var parts = tag[4..^1].Split(',', 2);
            if (parts.Length == 2 && uint.TryParse(parts[0], out var group) && uint.TryParse(parts[1], out var key))
            {
                if (!ValidEntries.Contains((group, key)))
                    return false;

                var evaluated = Plugin.Evaluator.Evaluate(new ReadOnlySeString(CreateFixedTranslation(group, key))).ToString();
                if (!evaluated.StartsWith('/'))
                    return false;

                bytes = Encoding.UTF8.GetBytes(evaluated);
                return true;
            }
        }

        return false;
    }

    private static byte[] CreateFixedTranslation(uint group, uint key)
    {
        using var rssb = new RentedSeStringBuilder();
        return rssb.Builder
            .BeginMacro(MacroCode.Fixed)
            .AppendUIntExpression(group - 1)
            .AppendUIntExpression(key)
            .EndMacro()
            .ToArray();
    }
}

public interface ISelectorPart { }

public class SingleRow(uint row) : ISelectorPart
{
    public uint Row { get; } = row;
}

public class IndexRange(uint start, uint end) : ISelectorPart
{
    public uint Start { get; } = start;
    public uint End { get; } = end;
}

public class NounMarker : ISelectorPart { }

public class ColumnSpecifier(uint column) : ISelectorPart
{
    public uint Column { get; } = column;
}

public class AutoTranslateEntry(uint group, uint row, string str, string title)
{
    public uint Group { get; } = group;
    public uint Row { get; } = row;
    public string Text { get; } = str;
    public string Title { get; } = title;
}
