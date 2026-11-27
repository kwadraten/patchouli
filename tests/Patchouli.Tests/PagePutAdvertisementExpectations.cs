namespace Patchouli.Tests;

internal static class PagePutAdvertisementExpectations
{
    internal static string Description(bool items, bool pages)
    {
        return pages
            ? items
                ? "Replace negotiated canonical item metadata (required expected_updated_at) or current source-page box batches (required source_revision). Other put scopes are capability_unavailable; no local fallback."
                : "Replace negotiated current source-page box batches only, with required source_revision. Item metadata and other put scopes are capability_unavailable; no local fallback."
            : "Replace one canonical items/{guid}.yml profile using required expected_updated_at from fetch. Only negotiated item metadata writes are delivered; other put scopes are capability_unavailable, with no local fallback.";
    }
}
