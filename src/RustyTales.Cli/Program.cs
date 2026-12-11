using RustyTales.Baked;
using RustyTales.Cli;
using RustyTales.Core.Domains;

// The built-in domains, then the native module domains this build bakes in.
return TalesCli.Run(args, Console.Out, Directory.GetCurrentDirectory(), TalesDomains.Build(BakedDomains.All));
