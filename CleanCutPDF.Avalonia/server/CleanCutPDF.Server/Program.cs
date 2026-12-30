using CleanCutPDF.Server;

if (args is ["set-password", ..])
{
    return await SetPasswordCommand.RunAsync(args[1..]);
}

await using var app = ServerApp.Build(args);
await app.RunAsync();
return 0;
