using System.CommandLine;
using SyncSystem.Publish.Cli.Commands;

var rootCmd = new RootCommand("syncpub - SyncSystem publish tool");
rootCmd.AddCommand(PublishCommand.Create());
rootCmd.AddCommand(VerifyCommand.Create());
rootCmd.AddCommand(ListCommand.Create());
rootCmd.AddCommand(InfoCommand.Create());
rootCmd.AddCommand(CleanDraftsCommand.Create());
rootCmd.AddCommand(CleanOrphansCommand.Create());
rootCmd.AddCommand(NotifyOnlyCommand.Create());

return await rootCmd.InvokeAsync(args);

