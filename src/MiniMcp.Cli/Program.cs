using MiniMcp.Cli;

using var signals = new CliSignals();
return await CliApplication.RunAsync(args, signals.Token);
