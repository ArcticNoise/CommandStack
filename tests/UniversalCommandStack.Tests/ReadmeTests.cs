namespace UniversalCommandStack.Tests;

public sealed class ReadmeTests
{
    [Fact]
    public void Readme_contains_the_sample_calls()
    {
        var root = FindRoot();
        var sample = File.ReadAllText(Path.Combine(root, "samples", "UniversalCommandStack.Samples", "GettingStarted.cs"));
        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        var skill = File.ReadAllText(Path.Combine(root, ".cursor", "skills", "universal-command-stack", "SKILL.md"));
        string[] markers =
        [
            "var stack = new CommandStack();",
            "stack.Execute(new Counter(change => value += change));",
            "await stack.ExecuteAsync(new AsyncCounter(change => value += change));",
            ".AddAsync(new AsyncCounter(change => value += change * 10))",
            ".AddSync(inner)",
            "catch (CommandStackBusyException)",
            "await stack.ExecuteAsync(new AsyncCounter(_ => { }), cts.Token);",
            "stack.Execute(new Counter(change => value += change * 2));",
            "new CommandStack(new CommandStackOptions { MaximumHistory = 2 })",
            "new CommandStack(new CommandStackOptions { QueueWhenBusy = true })",
        ];

        foreach (var marker in markers)
        {
            Assert.Contains(marker, sample);
            Assert.Contains(marker, readme);
        }

        Assert.Contains("UniversalCommandStack", skill);
        Assert.Contains("new CommandStack()", skill);
        Assert.DoesNotContain("namespace ArcticNoise", sample + readme + skill);
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UniversalCommandStack.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Repository root was not found.");
    }
}
