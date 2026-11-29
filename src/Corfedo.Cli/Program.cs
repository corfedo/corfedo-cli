using Corfedo.Cli;

try { return await CliApplication.RunAsync(args, Console.OpenStandardOutput(), Console.Out, Console.Error,
    terminal: Corfedo.Cli.Output.CliTerminal.Detect()); }
catch (IOException) { return 9; }
