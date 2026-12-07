using System.Text;
using System.Text.Json.Nodes;
using Patchouli.Remote;

namespace Patchouli.Tests;

/// <summary>Emulates an authenticated older peer that omits only the named optional capabilities.</summary>
internal sealed class PeerCapabilityOmissionHandler(HttpMessageHandler inner, params string[] flags)
    : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
        if (request.RequestUri!.AbsolutePath == CatalogPeerProtocol.SessionPath && response.IsSuccessStatusCode)
        {
            JsonNode root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
            foreach (string flag in flags)
            {
                root["value"]!["capabilities"]!.AsObject().Remove(flag);
            }

            response.Content = new StringContent(root.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return response;
    }
}
