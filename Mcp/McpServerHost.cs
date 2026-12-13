using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gekpull.Mcp;

/// <summary>
/// Hosts the in-app MCP server (Streamable HTTP) on 127.0.0.1 only.
/// Requests that carry a non-loopback Origin header are rejected, so a web page in a browser
/// can't drive the app (DNS-rebinding protection, as the MCP spec asks for local servers).
/// </summary>
public sealed class McpServerHost(GekpullTools tools, SimulatorTools simTools, PassThroughTools passTools,
    SerialPassThroughTools serialPassTools) : IAsyncDisposable
{
    public const int DefaultPort = 5020;

    private WebApplication? _app;

    public bool IsRunning => _app is not null;
    public int Port { get; private set; }
    public string Url => $"http://127.0.0.1:{Port}/mcp";

    /// <summary>Port from GEKPULL_MCP_PORT, else <see cref="DefaultPort"/>.</summary>
    public static int ConfiguredPort =>
        int.TryParse(Environment.GetEnvironmentVariable("GEKPULL_MCP_PORT"), out var p) && p is > 0 and < 65536
            ? p
            : DefaultPort;

    public async Task StartAsync(int port)
    {
        if (_app is not null)
            return;

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        // The default ConsoleLifetime takes over SIGTERM/SIGINT (Ctrl+C) and cancels the process exit,
        // so the app would no longer quit on a signal. The app shuts the server down itself, so turn it off.
        builder.Services.AddSingleton<IHostLifetime, NoSignalLifetime>();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new() { Name = "gekpull", Version = "1.0.0" };
                o.ServerInstructions =
                    "Gekpull is a Modbus RTU master (poll tool) running on the user's desktop. " +
                    "Call get_status first. read_registers returns the live table with decoded, scaled values. " +
                    "start_polling (re)starts polling with new settings; the user sees every change in the app. " +
                    "Use get_traffic to diagnose timeouts, CRC errors and exception responses. " +
                    "The sim_* tools drive the built-in Modbus slave simulator (TCP or RTU), a separate test device " +
                    "whose registers they may write; call sim_get_status first. " +
                    "The passthrough_* tools and get_passthrough run the TCP Pass-through, which only relays an application's " +
                    "own traffic to a device and decodes it (it never sends bytes of its own). " +
                    "serial_passthrough_start/stop and get_serial_passthrough do the same for a serial device: the application " +
                    "opens a virtual serial port and Gekpull forwards its bytes to the real port unchanged.";
            })
            .WithHttpTransport()
            .WithTools(tools)
            .WithTools(simTools)
            .WithTools(passTools)
            .WithTools(serialPassTools);

        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !(Uri.TryCreate(origin, UriKind.Absolute, out var u) && u.IsLoopback))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next();
        });
        app.MapMcp("/mcp");

        await app.StartAsync().ConfigureAwait(false); // throws if the port is taken
        _app = app;
        Port = port;
    }

    public async Task StopAsync()
    {
        if (_app is not { } app)
            return;
        _app = null;
        await app.StopAsync().ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

/// <summary>Host lifetime that registers no signal handlers (see McpServerHost.StartAsync).</summary>
internal sealed class NoSignalLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
