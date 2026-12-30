using System.Text;

namespace CleanCutPDF.Server;

/// <summary>"set-password": the only way to set the admin password, so it takes access to the server itself.</summary>
internal static class SetPasswordCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var builder = ServerApp.CreateBuilder(args);
        var auth = new AdminAuth(ServerApp.ReadOptions(builder.Configuration), TimeProvider.System);
        var password = Ask($"New admin password (at least {AdminAuth.MinimumPasswordLength} characters): ");
        if (!Console.IsInputRedirected && Ask("Type it again: ") != password)
        {
            Console.Error.WriteLine("The two passwords are different. Nothing was changed.");
            return 1;
        }

        try
        {
            await auth.SetPasswordAsync(password);
        }
        catch (ApiException error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        Console.WriteLine("The admin password is set. Anyone who was signed in has to sign in again.");
        return 0;
    }

    private static string Ask(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine() ?? "";
        }

        var text = new StringBuilder();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                text.Length = Math.Max(0, text.Length - 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return text.ToString();
    }
}
