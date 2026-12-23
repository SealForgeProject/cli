using System.Text;

namespace SealForge.Cli;

public interface ICliEnvironment
{
    string? GetEnvironmentVariable(string name);
    bool IsWindows { get; }
    string? LocalApplicationDataPath { get; }
}

public sealed class SystemCliEnvironment : ICliEnvironment
{
    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);
    public bool IsWindows => OperatingSystem.IsWindows();

    public string? LocalApplicationDataPath
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                var configured = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (!string.IsNullOrWhiteSpace(configured))
                    return configured;
            }
            return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
    }
}

public interface ICliConsole
{
    TextWriter Out { get; }
    TextWriter Error { get; }
    string? ReadLine(string prompt);
    string? ReadSecret(string prompt);
}

public sealed class SystemCliConsole : ICliConsole
{
    public TextWriter Out => Console.Out;
    public TextWriter Error => Console.Error;

    public string? ReadLine(string prompt)
    {
        Out.Write(prompt);
        Out.Flush();
        return Console.ReadLine();
    }

    public string? ReadSecret(string prompt)
    {
        Out.Write(prompt);
        Out.Flush();
        if (Console.IsInputRedirected)
            return Console.ReadLine();

        var buffer = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Out.WriteLine();
                return buffer.ToString();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length > 0) buffer.Length--;
                continue;
            }
            if (key.Key == ConsoleKey.C && (key.Modifiers & ConsoleModifiers.Control) != 0)
            {
                Out.WriteLine();
                return null;
            }
            if (!char.IsControl(key.KeyChar))
                buffer.Append(key.KeyChar);
        }
    }
}

public sealed class CliUsageException : Exception
{
    public CliUsageException(string message) : base(message) { }
}

public sealed class CliConfigurationException : Exception
{
    public CliConfigurationException(string message, Exception? inner = null, bool existingConfigurationPreserved = true)
        : base(message, inner)
    {
        ExistingConfigurationPreserved = existingConfigurationPreserved;
    }

    public bool ExistingConfigurationPreserved { get; }
}

public sealed class CliUserCancelledException : Exception
{
    public CliUserCancelledException(string message) : base(message) { }
}

public sealed class CliLocalFileException : Exception
{
    public CliLocalFileException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class ProfileFormatException : Exception
{
    public ProfileFormatException(string message, Exception? inner = null) : base(message, inner) { }
}
