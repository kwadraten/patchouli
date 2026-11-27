using FluentAssertions;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Mcp;
using Patchouli.UI.Device;
using Patchouli.UI.Services;

namespace Patchouli.Tests;

public sealed class DeviceVirtualAddressParserTests
{
    public static IEnumerable<object[]> Addresses()
    {
        const string id = "11111111-1111-1111-1111-111111111111";
        const string revision = "22222222-2222-2222-2222-222222222222";
        const string box = "33333333-3333-3333-3333-333333333333";
        foreach (string path in new[]
                 {
                     "", "library.yml", "items/", "texts/", "translations/", "csl-styles/", $"items/{id}.yml",
                     $"items/{id}.bib", $"texts/{id}/", $"texts/{id}/page-1.xml",
                     $"texts/{id}/page-2.xml?rev={revision}&box={box}", $"texts/{id}/page-1.xml?box={box}",
                     $"texts/{id}/map.xml", $"translations/{id}/", $"translations/{id}/page-2.xml", "images/",
                     $"images/{id}/", $"images/{id}/page-1.png", "csl-styles/apa.csl", "runs/", "runs/ocr/",
                     $"runs/ocr/{id}/status", "runs/translation/", $"runs/translation/{id}/status", "runs/metadata/",
                     $"runs/metadata/{id}/status", "plugin/", "plugin/demo/", "plugin/demo/views/notes",
                     "plugin/demo/views/a/b", "plugin/demo/views", "items/not-a-guid.yml", $"texts/{id}/page-0.xml",
                     $"texts/{id}/page-1.xml?rev=bad", $"texts/{id}/page-1.xml?evref=old", "unknown/resource",
                     $"evidence/{id}/page-1.xml", $"documents/{id}/page-1.md"
                 })
        {
            yield return new object[] { "patchouli://" + path };
        }

        yield return new object[] { "not a URI" };
        yield return new object[] { "PATCHOULI://items/11111111-1111-1111-1111-111111111111.yml" };
        yield return new object[] { "items/11111111-1111-1111-1111-111111111111.yml" };
        yield return new object[] { "patchouli://items/\n" };
        yield return new object[] { "" };
    }

    [Theory]
    [MemberData(nameof(Addresses))]
    public void Pre_session_virtual_address_projection_reuses_authoritative_parser_and_exact_validation(string uri)
    {
        Result<McpUriParseResult> expected = McpResourceUris.Parse(uri);
        Result<DeviceVirtualAddress> actual = HostServices.DeviceVirtualAddresses.Parse(uri);
        actual.IsSuccess.Should().Be(expected.IsSuccess);
        actual.ErrorCode.Should().Be(expected.ErrorCode);
        actual.ErrorMessage.Should().Be(expected.ErrorMessage);
        if (expected.IsFailure)
        {
            return;
        }

        actual.Value.Kind.ToString().Should().Be(expected.Value.Kind.ToString());
        actual.Value.ItemId.Should().Be(expected.Value.ItemId);
        actual.Value.DocumentId.Should().Be(expected.Value.DocumentId);
        actual.Value.PageIndex.Should().Be(expected.Value.PageIndex,
            "device parser retains one-based physical index; MainWindow owns the zero-based navigation conversion");
        actual.Value.TreeRevisionId.Should().Be(expected.Value.TreeRevisionId);
        actual.Value.BoxId.Should().Be(expected.Value.BoxId);
        actual.Value.PluginId.Should().Be(expected.Value.PluginId);
        actual.Value.PluginPath.Should().Be(expected.Value.PluginPath);
    }

    [Theory]
    [MemberData(nameof(Addresses))]
    public void Desktop_TryParse_and_legacy_IsValid_share_exact_guard_and_authoritative_grammar_once(string uri)
    {
        CountingParser parser = new();
        bool valid = DesktopUriActivation.TryParse(uri, parser, out DeviceVirtualAddress? address);
        valid.Should().Be(DesktopUriActivation.IsValid(uri),
            "valid, invalid and grammar-valid unsupported resources must have identical desktop acceptance");
        parser.Calls.Should()
            .Be(uri.StartsWith("patchouli://", StringComparison.OrdinalIgnoreCase) && !uri.Any(char.IsControl) ? 1 : 0);
        if (valid)
        {
            address.Should().BeSameAs(parser.Value,
                "return the actual parsed DTO, not a second parse or reconstruction");
        }
        else
        {
            address.Should().BeNull();
        }
    }

    private sealed class CountingParser : IDeviceVirtualAddressParser
    {
        public int Calls;
        public DeviceVirtualAddress? Value;

        public Result<DeviceVirtualAddress> Parse(string uri)
        {
            Calls++;
            Result<DeviceVirtualAddress> result = HostServices.DeviceVirtualAddresses.Parse(uri);
            if (result.IsSuccess)
            {
                Value = result.Value;
            }

            return result;
        }
    }

    [Fact]
    public void Address_kind_projection_is_one_to_one_not_a_navigation_policy_classifier()
    {
        Enum.GetNames<DeviceVirtualAddressKind>().Should().Equal(Enum.GetNames<McpUriKind>());
        Enum.GetValues<DeviceVirtualAddressKind>().Select(kind => (int)kind).Should()
            .Equal(Enum.GetValues<McpUriKind>().Select(kind => (int)kind));
        typeof(IDeviceVirtualAddressParser).GetMethods().Should().ContainSingle().Which.GetParameters().Single()
            .ParameterType.Should().Be(typeof(string));
        typeof(DeviceVirtualAddress).GetProperties().Select(property => property.Name).Should().Equal("Kind", "ItemId",
            "DocumentId", "PageIndex", "TreeRevisionId", "BoxId", "PluginId", "PluginPath");
    }
}
