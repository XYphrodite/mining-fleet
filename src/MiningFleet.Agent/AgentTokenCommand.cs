using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiningFleet.Agent;

internal static class AgentTokenCommand
{
    public static int Run(string[] args, string directory)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Usage: mining-fleet-agent set-token (token is read from standard input)");
            return 1;
        }

        try
        {
            Console.Error.Write("Fleet token: ");
            var token = ReadToken().Trim().Trim('\uFEFF');
            Console.Error.WriteLine();
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Token cannot be empty.");

            var path = Path.Combine(directory, "appsettings.json");
            var root = JsonNode.Parse(File.ReadAllText(path))?.AsObject()
                ?? throw new InvalidOperationException("Invalid settings file.");
            var agent = root["Agent"]?.AsObject()
                ?? throw new InvalidOperationException("Agent settings are missing.");
            agent["Token"] = token;

            var temporary = Path.Combine(directory, $".appsettings.{Guid.NewGuid():N}.tmp");
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    writer.WriteLine(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }

            Console.WriteLine("Token saved. Restart the agent service to apply it.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not update token: {ex.Message}");
            return 1;
        }
    }

    private static string ReadToken()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) return value.ToString();
            if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
            else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
    }
}
