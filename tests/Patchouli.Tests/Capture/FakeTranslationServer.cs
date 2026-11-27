using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Patchouli.Tests.Capture;

/// <summary>Actual ephemeral loopback Kestrel server: production HttpClient, not a mocked message handler.</summary>
internal sealed class FakeTranslationServer(WebApplication application) : IAsyncDisposable
{
    public string BaseUrl => application.Urls.Single();
    public ConcurrentQueue<TranslationRequest> Requests { get; } = new();

    public static async Task<FakeTranslationServer> StartAsync(params TranslationReply[] replies)
    {
        ConcurrentQueue<TranslationReply> queue = new(replies);
        return await StartAsync(async context =>
        {
            TranslationReply reply = queue.TryDequeue(out TranslationReply? next)
                ? next
                : new TranslationReply(500, "Unexpected request");
            context.Response.StatusCode = reply.Status;
            context.Response.ContentType = reply.ContentType;
            if (reply.Location is not null)
            {
                context.Response.Headers.Location = reply.Location;
            }

            await context.Response.WriteAsync(reply.Body, context.RequestAborted);
        });
    }

    public static async Task<FakeTranslationServer> StartAsync(Func<HttpContext, Task> handler)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        FakeTranslationServer server = new(app);
        app.Run(async context =>
        {
            using StreamReader reader = new(context.Request.Body);
            string body = await reader.ReadToEndAsync(context.RequestAborted);
            server.Requests.Enqueue(new TranslationRequest(context.Request.Method, context.Request.Path,
                context.Request.ContentType, body));
            await handler(context);
        });
        await app.StartAsync();
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await application.StopAsync();
        await application.DisposeAsync();
    }
}

internal sealed record TranslationReply(
    int Status,
    string Body,
    string ContentType = "application/json",
    string? Location = null);

internal sealed record TranslationRequest(string Method, string Path, string? ContentType, string Body);
