using System.Net;
using System.Text.Json;
using Acoubyte.Audio;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Acoubyte.AudioBridge;

internal static class BridgeHost
{
    public static WebApplication Create(BridgeOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<HostOptions>(settings => settings.ShutdownTimeout = TimeSpan.FromSeconds(4));
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 16 * 1024;
            server.Listen(IPAddress.Loopback, options.WebPort, listen => listen.Protocols = HttpProtocols.Http1);
            foreach (int port in options.PcmPorts)
                server.Listen(options.PcmBind, port, listen => listen.Protocols = HttpProtocols.Http1);
        });

        var runtime = new BridgeRuntime(options);
        builder.Services.AddHostedService(_ => runtime);
        var app = builder.Build();
        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            int port = context.Connection.LocalPort;
            if (port != options.WebPort)
            {
                if (context.Request.Path == PcmWebSocket.Path && runtime.Endpoints.TryGetValue(port, out BridgeEndpoint? endpoint))
                    await endpoint.AcceptAsync(context, app.Lifetime.ApplicationStopping);
                else
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            string host = context.Request.Host.Host;
            if (!host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (HttpMethods.IsPut(context.Request.Method) && context.Request.Headers.TryGetValue("Origin", out var origin)
                && !string.Equals(origin.ToString(), $"http://{context.Request.Host}", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            await next(context);
        });

        MapAsset(app, "/", "index.html", "text/html");
        MapAsset(app, "/bridge.css", "bridge.css", "text/css");
        MapAsset(app, "/bridge.js", "bridge.js", "text/javascript");
        app.MapGet("/api/config", () => Results.Json(new
        {
            pcmBind = options.PcmBind.ToString(),
            PcmWebSocket.SampleRate,
            PcmWebSocket.FrameMilliseconds,
            fields = ImpairmentSettings.Fields,
            presets = ImpairmentSettings.Presets,
        }));
        app.MapGet("/api/lines", () => Results.Json(runtime.Lines.Select(line => line.Snapshot())));
        app.MapPut("/api/lines/{id:int}/{direction}", async (int id, string direction, HttpRequest request, CancellationToken token) =>
        {
            if (id < 1 || id > runtime.Lines.Length)
                return Results.NotFound();
            BridgeDirection? path = runtime.Lines[id - 1].FindDirection(direction);
            if (path is null)
                return Results.NotFound();
            if (!request.HasJsonContentType())
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            try
            {
                var values = await request.ReadFromJsonAsync<Dictionary<string, double>>(token);
                if (values is null)
                    return Results.BadRequest(new { error = "需要一个干扰参数对象。" });
                path.Configure(ImpairmentSettings.Create(values));
                return Results.Json(path.Snapshot());
            }
            catch (Exception exception) when (exception is ArgumentException or JsonException)
            {
                return Results.BadRequest(new { error = exception is ArgumentException ? exception.Message : "干扰参数必须是 JSON 数字。" });
            }
        });
        return app;
    }

    private static void MapAsset(WebApplication app, string route, string file, string type) =>
        app.MapGet(route, () => Results.Stream(
            typeof(BridgeHost).Assembly.GetManifestResourceStream($"Acoubyte.AudioBridge.Web.{file}")
                ?? throw new InvalidOperationException($"缺少内置网页文件 {file}。"),
            $"{type}; charset=utf-8"));
}
