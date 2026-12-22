using SealForge.Cli;

return await SealForgeEntry.RunAsync(args);

internal static class SealForgeEntry
{
    public static async Task<int> RunAsync(string[] args)
    {
        var services = CliServices.CreateDefault();
        using var httpClient = services.HttpClient;
        using var cancellation = new CancellationTokenSource();
        var presses = 0;
        ConsoleCancelEventHandler handler = (_, eventArgs) =>
        {
            if (Interlocked.Increment(ref presses) == 1)
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            }
            else
            {
                eventArgs.Cancel = false;
            }
        };
        Console.CancelKeyPress += handler;
        try
        {
            var application = new CliApplication(services);
            return await application.RunAsync(args, cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }
}
