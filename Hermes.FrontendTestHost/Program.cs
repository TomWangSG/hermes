namespace Hermes.FrontendTestHost;

/// <summary>
/// Starts Hermes on a real Kestrel port for the Playwright suite. Stop with Ctrl+C or by closing stdin.
///   dotnet run --project Hermes.FrontendTestHost -- --port 5320 --roles "Hermes Admin"
/// (An explicit class rather than top-level statements, so it does not collide with Hermes's Program.)
/// </summary>
public static class FrontendTestHostEntryPoint
{
    public static async Task Main(string[] args)
    {
        string? GetArgument(string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        int port = int.TryParse(GetArgument("--port") ?? Environment.GetEnvironmentVariable("HERMES_FRONTEND_TEST_PORT"), out int parsedPort)
            ? parsedPort
            : 5320;
        string[] roles = (GetArgument("--roles") ?? Environment.GetEnvironmentVariable("HERMES_FRONTEND_TEST_ROLES") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        using HermesFrontendTestFactory factory = new(roles.Length > 0 ? roles : null);
        factory.UseKestrel(port);
        factory.StartServer();

        Console.WriteLine($"HERMES_FRONTEND_TEST_HOST_READY http://localhost:{port}/");
        Console.WriteLine($"Document store: {factory.Data.DocumentRoot}");

        using CancellationTokenSource stop = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };

        _ = Task.Run(() =>
        {
            // The Node runner keeps stdin open; when it exits or closes the pipe the host shuts down too.
            while (Console.In.Read() >= 0)
            {
            }

            stop.Cancel();
        });

        try
        {
            await Task.Delay(Timeout.Infinite, stop.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
