using CommentRapid.VisualStudio;

internal static class ConfigurationChecks
{
    public static void Run()
    {
        var solution = Directory.CreateTempSubdirectory("commentrapid-");
        var project = solution.CreateSubdirectory("Ledger");
        var solutionFile = Path.Combine(solution.FullName, CommentConfiguration.FileName);
        var projectFile = Path.Combine(project.FullName, CommentConfiguration.FileName);
        try
        {
            var token = CancellationToken.None;
            var defaults = CommentConfiguration.Load(solution.FullName, project.FullName, token);
            var regions = CommentScanner.ScanCandidates("""
                // This declaration comment is eligible for collapse.
                class Ledger
                {
                    // A grouped comment above a field provides context.
                    // TODO preserve the entire group for the developer.
                    int field;

                    // var posted = totals.Count;
                    int posted;

                    void Open()
                    {
                        // This comment appears inside the method body.
                        return;
                    }
                }
                """, token);
            Require(defaults.Match(regions[0], token) == CommentAction.Collapse, "standalone declaration matches the defaults");
            Require(regions.Skip(1).All(region => defaults.Match(region, token) is null), "defaults exclude directives, commented-out code and method body comments");
            Require(!defaults.IncludesDocument("Generated.g.cs", "Ledger") &&
                !defaults.IncludesDocument("src/Tests/Example.cs", "Ledger") &&
                defaults.IncludesDocument("src/Ledger/Entry.cs", "Ledger"), "default path globs");

            var ideDefaults = new CommentConfigurationDefaults(0, false, false,
                true, CommentAction.Copy, false, CommentAction.Collapse, true, CommentAction.Collapse);
            var fromOptions = CommentConfiguration.Load(solution.FullName, project.FullName, token, ideDefaults);
            Require(fromOptions.Match(regions[3], token) == CommentAction.Copy &&
                fromOptions.Match(CommentScanner.ScanCandidates("/* block */", token).Single(), token) is null,
                "Visual Studio defaults take effect in the absence of configuration files");

            File.WriteAllText(solutionFile, """
                {
                  "schemaVersion": 1,
                  "notesFolder": "meta/notes",
                  "scan": {
                    "placement": "anywhere",
                    "minLength": 30,
                    "styles": { "line": { "action": "copy" }, "block": { "include": false } },
                    "projects": { "include": ["Ledg?r*"], "exclude": ["*Tests"] }
                  }
                }
                """);
            File.WriteAllText(projectFile, """
                { "scan": { "minLength": 0, "includeOnlyMatching": "^//!" } }
                """);
            var config = CommentConfiguration.Load(solution.FullName, project.FullName, token);
            var marked = CommentScanner.ScanCandidates("//! note\nclass Example {}", token).Single();
            Require(config.Match(marked, token) == CommentAction.Copy && config.Match(regions[0], token) is null,
                "project minimum and raw regex override solution fields while inheriting the action");
            Require(config.NotesFolder == "meta/notes" && config.Match(CommentScanner.ScanCandidates("/* ! */", token).Single(), token) is null,
                "solution folder and style exclusion survive project override");
            Require(config.IncludesDocument("Ledger/Entry.cs", "Ledger") &&
                !config.IncludesDocument("Ledger/Entry.cs", "LedgerTests") &&
                !config.IncludesDocument("Ledger/Entry.cs", "Other"), "project include and exclude filters");

            File.WriteAllText(solutionFile, """
                { "scan": { "minLength": 30, "styles": { "line": { "action": "collapse" } } } }
                """);
            var merged = CommentConfiguration.Load(solution.FullName, project.FullName, token, ideDefaults);
            Require(merged.Match(marked, token) == CommentAction.Collapse,
                "project minimum overrides the solution minimum, and the solution action overrides Visual Studio defaults");

            File.WriteAllText(projectFile, "{\n  \"notesFolder\": \"../private-data\"\n}");
            ExpectConfigurationError(() => CommentConfiguration.Load(solution.FullName, project.FullName, token), "notesFolder");

            File.WriteAllText(projectFile, "{\n  \"scan\": { \"includeOnlyMatching\": \"[\" }\n}");
            ExpectConfigurationError(() => CommentConfiguration.Load(solution.FullName, project.FullName, token), "scan.includeOnlyMatching");

            File.WriteAllText(projectFile, "{\n  \"scan\": { \"includeOnlyMatching\": \"^(a+)+$\" }\n}");
            config = CommentConfiguration.Load(solution.FullName, project.FullName, token);
            var timeout = CommentScanner.ScanCandidates("// " + new string('a', 4_096) + "!\nclass Example {}", token).Single();
            ExpectConfigurationError(() => config.Match(timeout, token), "exceeded the match time limit");
        }
        finally
        {
            File.Delete(projectFile);
            File.Delete(solutionFile);
            project.Delete();
            solution.Delete();
        }
    }

    private static void ExpectConfigurationError(Action action, string description)
    {
        try
        {
            action();
        }
        catch (CommentConfigurationException error) when (error.Message.Contains("line 2", StringComparison.Ordinal) &&
            error.Message.Contains(description, StringComparison.Ordinal) && !error.Message.Contains("private-data", StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException("Expected a configuration diagnostic for " + description + ".");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException("Comment configuration check failed: " + description + ".");
    }
}
