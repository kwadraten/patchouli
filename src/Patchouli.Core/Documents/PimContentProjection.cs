using System.Globalization;
using System.Text;
using System.Xml;

namespace Patchouli.Core.Documents;

public static class PimContent
{
    public static bool Supports(string boxType, string? subType, PimPayload payload)
    {
        return boxType switch
        {
            DocumentBoxType.List or DocumentBoxType.Index => payload is PimListPayload,
            DocumentBoxType.Code => subType == DocumentBoxType.Algorithm && payload is PimTextPayload,
            DocumentBoxType.Equation or DocumentBoxType.Table or DocumentBoxType.Image or DocumentBoxType.Chart
                or DocumentBoxType.LogicalPage or DocumentBoxType.Algorithm => false,
            _ => DocumentBoxType.IsKnown(boxType) && payload is PimTextPayload
        };
    }

    public static bool IsValid(PimPayload payload)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);

        bool Id(string id)
        {
            return Valid(id) && id.Length <= 128 && !id.Any(char.IsWhiteSpace) && ids.Add(id);
        }

        bool Inlines(IReadOnlyList<PimInline>? nodes, int depth = 0)
        {
            if (nodes is not { Count: > 0 } || depth > 16)
            {
                return false;
            }

            foreach (PimInline node in nodes)
            {
                bool valid = node switch
                {
                    PimText text => Valid(text.T),
                    PimMark mark => mark.Kind is "em" or "strong" or "underline" or "strike" or "sup" or "sub"
                        or "code" or "emph-dot" && Inlines(mark.C, depth + 1),
                    PimRuby ruby => Valid(ruby.Rt) && ruby.Side is "right" or "left" &&
                                    ruby.Kind is "furigana" or "zhuyin" or "gloss" && Inlines(ruby.Base, depth + 1),
                    PimKunten k => new[] { k.Kaeriten, k.Okurigana, k.LeftOkurigana, k.Saidoku }
                        .Where(value => value != null).All(Valid) && k is not (null, null, null, null),
                    PimWarichu w => w.Lines is { Count: 2 } && w.Lines.All(line => Inlines(line, depth + 1)),
                    PimDamage d => d.Kind is "wormhole" or "ink" or "torn" or "lacuna" &&
                                   d.Extent is null or > 0 && Confidence(d.Cert) &&
                                   (d.Supplied is null || Inlines(d.Supplied, depth + 1)),
                    PimUnclear u => Confidence(u.Cert) && Inlines(u.C, depth + 1),
                    PimEntity e => Id(e.Id) && e.Type is "person" or "place" or "time" or "org" or "office"
                        or "work" or "custom" && Optional(e.Join) && Inlines(e.C, depth + 1),
                    PimNoteRef n => Id(n.Id) && Valid(n.Marker),
                    PimNoteLabel n => Valid(n.Label),
                    PimXRef x => Id(x.Id) && Valid(x.Kind) && Optional(x.Label) && Inlines(x.C, depth + 1),
                    PimCite c => Id(c.Id) && Inlines(c.C, depth + 1),
                    PimLink l => Id(l.Id) && Valid(l.Uri) && Uri.TryCreate(l.Uri, UriKind.Absolute, out Uri? uri) &&
                                 uri.Scheme is "https" or "http" && Inlines(l.C, depth + 1),
                    PimLineBreak b => b.Kind is "soft" or "physical",
                    PimOpaqueInline o => Valid(o.Codec) && o.Version > 0 && Valid(o.Source) && Optional(o.Plain),
                    _ => false
                };
                if (!valid)
                {
                    return false;
                }
            }

            return true;
        }

        if (payload is PimTextPayload text)
        {
            return text.Blocks is { Count: > 0 } && text.Blocks.All(block => block switch
            {
                PimHeading h => h.Level is >= 1 and <= 6 && Inlines(h.C),
                PimParagraph p => Inlines(p.C),
                PimQuote q => Inlines(q.C),
                PimNoteBlock n => Inlines(n.C),
                PimOpaqueBlock o => Valid(o.Codec) && o.Version > 0 && Valid(o.Source) && Optional(o.Plain),
                _ => false
            });
        }

        if (payload is not PimListPayload list || list.Items is not { Count: > 0 } ||
            list.MarkerStyle is not ("bullet" or "decimal" or "cjk" or "literal" or "unknown") ||
            list.Start is < 0)
        {
            return false;
        }

        int previousLevel = -1;
        foreach (PimListItem item in list.Items)
        {
            if (item is null || !Id(item.ItemId) || item.ItemId[0] != 'i' ||
                !int.TryParse(item.ItemId.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int seq) ||
                seq < 1 || seq >= list.NextSeq || item.ItemId[1] == '0' ||
                item.Level is < 0 or > 32 || (item.Level > previousLevel + 1 && !item.ContinuesPrevItem) ||
                (item.ContinuesPrevItem && previousLevel >= 0) || !Optional(item.Marker) || !Inlines(item.Content))
            {
                return false;
            }

            previousLevel = item.Level;
        }

        return true;
    }

    private static bool Confidence(double? value)
    {
        return value is null or >= 0 and <= 1;
    }

    private static bool Optional(string? value)
    {
        return value is null || Valid(value);
    }

    private static bool Valid(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        try
        {
            XmlConvert.VerifyXmlChars(value);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    public static string BaseText(PimPayload payload)
    {
        return Project(payload, Projection.Body);
    }

    public static string ReadingText(PimPayload payload)
    {
        return Project(payload, Projection.Reading);
    }

    public static string Markdown(PimPayload payload)
    {
        return Project(payload, Projection.Markdown);
    }

    public static string TranslationText(PimPayload payload)
    {
        return Project(payload, Projection.Translation);
    }

    private enum Projection
    {
        Body,
        Reading,
        Markdown,
        Translation
    }

    private static string Project(PimPayload payload, Projection mode)
    {
        bool markdown = mode == Projection.Markdown;

        string Inline(IEnumerable<PimInline> content)
        {
            StringBuilder result = new();
            foreach (PimInline node in content)
            {
                string value = node switch
                {
                    PimText t when markdown => Escape(t.T),
                    PimText t when mode != Projection.Reading => t.T,
                    PimMark { Kind: "code" } m when markdown =>
                        InlineCode(BaseText(new PimTextPayload([new PimParagraph(m.C)]))),
                    PimMark m when markdown => Decorate(m.Kind, Inline(m.C)),
                    PimMark m => Inline(m.C),
                    PimRuby r when mode == Projection.Reading => r.Rt + " ",
                    PimRuby r => Inline(r.Base),
                    PimKunten k when mode == Projection.Reading => string.Join(" ",
                        new[] { k.Okurigana, k.LeftOkurigana, k.Saidoku, k.Kaeriten }.Where(s => s != null)) + " ",
                    PimWarichu w when markdown => "（" + string.Join(" / ", w.Lines.Select(Inline)) + "）",
                    PimDamage { Supplied: { } supplied } => Inline(supplied),
                    PimDamage when markdown => "□",
                    PimUnclear u => Inline(u.C),
                    PimEntity e => Inline(e.C),
                    PimNoteRef n when markdown => Escape(n.Marker),
                    PimNoteLabel n when markdown => Escape(n.Label),
                    PimXRef x => Inline(x.C),
                    PimCite c => Inline(c.C),
                    PimLink l => Inline(l.C),
                    PimLineBreak when markdown => "\n",
                    PimLineBreak { Kind: "soft" } when mode != Projection.Reading => " ",
                    PimOpaqueInline o => Opaque(o.Plain, o.Codec, mode),
                    _ => string.Empty
                };
                result.Append(value);
            }

            return result.ToString();
        }

        if (payload is PimListPayload list)
        {
            return string.Join("\n", list.Items.Select((item, index) =>
            {
                string value = Inline(item.Content);
                if (mode == Projection.Reading)
                {
                    return value.TrimEnd(' ');
                }

                if (!markdown || item.ContinuesPrevItem)
                {
                    return value;
                }

                string marker = item.Marker ?? (list.Ordered == true ? $"{(long)(list.Start ?? 1) + index}." : "-");
                return new string(' ', item.Level * 4) + marker + " " + value;
            }));
        }

        IEnumerable<string> blocks = ((PimTextPayload)payload).Blocks.Select(block => block switch
        {
            PimParagraph p => Inline(p.C),
            PimHeading h => (markdown ? new string('#', h.Level) + " " : "") + Inline(h.C),
            PimQuote q => (markdown ? "> " : "") + Inline(q.C),
            PimNoteBlock n when markdown => Inline(n.C),
            PimOpaqueBlock o => Opaque(o.Plain, o.Codec, mode),
            _ => string.Empty
        });
        string projected = string.Join(markdown ? "\n\n" : "\n", blocks.Where(value => value.Length > 0));
        return mode == Projection.Reading ? projected.TrimEnd(' ') : projected;
    }

    private static string Opaque(string? plain, string codec, Projection mode)
    {
        return mode switch
        {
            Projection.Reading => "",
            Projection.Markdown => Escape(plain ?? $"[{codec}]"),
            _ => plain ?? ""
        };
    }

    private static string Escape(string text)
    {
        StringBuilder result = new();
        foreach (char c in text)
        {
            if ("\\*_~[]<>#|$`".Contains(c))
            {
                result.Append('\\');
            }

            result.Append(c);
        }

        return result.ToString();
    }

    private static string InlineCode(string value)
    {
        string fence = new('`', value.Split('`').Length);
        return $"{fence} {value} {fence}";
    }

    private static string Decorate(string kind, string value)
    {
        return kind switch
        {
            "strong" => "**" + value + "**",
            "em" => "*" + value + "*",
            "strike" => "~~" + value + "~~",
            "sup" => "^" + value + "^",
            "sub" => "~" + value + "~",
            _ => value
        };
    }
}
