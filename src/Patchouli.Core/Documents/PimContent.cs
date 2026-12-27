using System.Text.Json.Serialization;

namespace Patchouli.Core.Documents;

public abstract record PimPayload : DocumentBoxPayload
{
    public abstract string ContentFormat { get; }
    public int ContentFormatVersion => 1;

    // Draft concurrency checks compare independent database reads, including nested lists and annotations.
    protected bool SameContent(PimPayload? other)
    {
        return ReferenceEquals(this, other) ||
               (other is not null && PimCodec.Serialize(this) == PimCodec.Serialize(other));
    }
}

public sealed record PimTextPayload(IReadOnlyList<PimBlock> Blocks) : PimPayload
{
    public override string ContentFormat => "pim";

    public bool Equals(PimTextPayload? other)
    {
        return SameContent(other);
    }

    public override int GetHashCode()
    {
        return StringComparer.Ordinal.GetHashCode(PimCodec.Serialize(this));
    }
}

public sealed record PimListPayload(
    bool? Ordered,
    int? Start,
    string MarkerStyle,
    int NextSeq,
    IReadOnlyList<PimListItem> Items) : PimPayload
{
    public override string ContentFormat => "pim-list";

    public bool Equals(PimListPayload? other)
    {
        return SameContent(other);
    }

    public override int GetHashCode()
    {
        return StringComparer.Ordinal.GetHashCode(PimCodec.Serialize(this));
    }
}

public sealed record PimListItem(
    string ItemId,
    int Level,
    string? Marker,
    bool ContinuesPrevItem,
    IReadOnlyList<PimInline> Content);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "node")]
[JsonDerivedType(typeof(PimParagraph), "paragraph")]
[JsonDerivedType(typeof(PimHeading), "heading")]
[JsonDerivedType(typeof(PimQuote), "quote")]
[JsonDerivedType(typeof(PimNoteBlock), "noteBlock")]
[JsonDerivedType(typeof(PimOpaqueBlock), "opaqueBlock")]
public abstract record PimBlock;

public sealed record PimParagraph(IReadOnlyList<PimInline> C) : PimBlock;

public sealed record PimHeading(int Level, IReadOnlyList<PimInline> C) : PimBlock;

public sealed record PimQuote(IReadOnlyList<PimInline> C) : PimBlock;

public sealed record PimNoteBlock(IReadOnlyList<PimInline> C) : PimBlock;

public sealed record PimOpaqueBlock(string Codec, int Version, string Source, string? Plain = null) : PimBlock;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "node")]
[JsonDerivedType(typeof(PimText), "text")]
[JsonDerivedType(typeof(PimMark), "mark")]
[JsonDerivedType(typeof(PimRuby), "ruby")]
[JsonDerivedType(typeof(PimKunten), "kunten")]
[JsonDerivedType(typeof(PimWarichu), "warichu")]
[JsonDerivedType(typeof(PimDamage), "damage")]
[JsonDerivedType(typeof(PimUnclear), "unclear")]
[JsonDerivedType(typeof(PimEntity), "entity")]
[JsonDerivedType(typeof(PimNoteRef), "noteRef")]
[JsonDerivedType(typeof(PimNoteLabel), "noteLabel")]
[JsonDerivedType(typeof(PimXRef), "xref")]
[JsonDerivedType(typeof(PimCite), "cite")]
[JsonDerivedType(typeof(PimLink), "link")]
[JsonDerivedType(typeof(PimLineBreak), "lineBreak")]
[JsonDerivedType(typeof(PimOpaqueInline), "opaqueInline")]
public abstract record PimInline;

public sealed record PimText(string T) : PimInline;

public sealed record PimMark(string Kind, IReadOnlyList<PimInline> C) : PimInline;

public sealed record PimRuby(
    IReadOnlyList<PimInline> Base,
    string Rt,
    string Side = "right",
    string Kind = "furigana") : PimInline;

public sealed record PimKunten(
    string? Kaeriten = null,
    string? Okurigana = null,
    string? LeftOkurigana = null,
    string? Saidoku = null) : PimInline;

public sealed record PimWarichu(IReadOnlyList<IReadOnlyList<PimInline>> Lines) : PimInline;

public sealed record PimDamage(
    string Kind,
    int? Extent = null,
    IReadOnlyList<PimInline>? Supplied = null,
    double? Cert = null) : PimInline;

public sealed record PimUnclear(IReadOnlyList<PimInline> C, double? Cert = null) : PimInline;

public sealed record PimEntity(string Id, string Type, IReadOnlyList<PimInline> C, string? Join = null) : PimInline;

public sealed record PimNoteRef(string Id, string Marker) : PimInline;

public sealed record PimNoteLabel(string Label) : PimInline;

public sealed record PimXRef(string Id, string Kind, IReadOnlyList<PimInline> C, string? Label = null) : PimInline;

public sealed record PimCite(string Id, IReadOnlyList<PimInline> C) : PimInline;

public sealed record PimLink(string Id, string Uri, IReadOnlyList<PimInline> C) : PimInline;

public sealed record PimLineBreak(string Kind) : PimInline;

public sealed record PimOpaqueInline(string Codec, int Version, string Source, string? Plain = null) : PimInline;
