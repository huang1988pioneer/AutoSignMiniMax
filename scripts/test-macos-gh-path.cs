#!/usr/bin/env dotnet
#:property PublishAot=false
#:include ../MiniMaxFlow/GitHubActionsService.cs

using MiniMaxFlow;

// Run on a Mac with Homebrew's gh installed. An empty profile lets the real
// CLI confirm it started without accessing the user's account or the network.
if (!OperatingSystem.IsMacOS() ||
    !(File.Exists("/opt/homebrew/bin/gh") || File.Exists("/usr/local/bin/gh")))
{
    Console.WriteLine("Skipped: requires macOS with Homebrew's gh.");
    return;
}

var config = Directory.CreateTempSubdirectory();
try
{
    Directory.SetCurrentDirectory("/");
    Environment.SetEnvironmentVariable("PATH", "/usr/bin:/bin:/usr/sbin:/sbin");
    Environment.SetEnvironmentVariable("GH_CONFIG_DIR", config.FullName);
    Environment.SetEnvironmentVariable("GH_TOKEN", null);
    Environment.SetEnvironmentVariable("GITHUB_TOKEN", null);

    await new GitHubActionsService().GetSnapshotAsync(20);
    throw new Exception("Expected gh to request sign-in for the empty profile.");
}
catch (InvalidOperationException exception) when (exception.Message.Contains("gh auth login"))
{
    Console.WriteLine("Passed: the dashboard started gh with Finder's restricted PATH.");
}
finally
{
    config.Delete(recursive: true);
}
