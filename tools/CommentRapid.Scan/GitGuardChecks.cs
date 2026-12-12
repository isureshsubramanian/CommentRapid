using System.ComponentModel;
using System.Diagnostics;

namespace CommentRapid.VisualStudio;

internal static class GitGuardChecks
{
    public static void Run()
    {
        try { Git(Path.GetTempPath(), "--version"); }
        catch (Win32Exception) { return; }

        var root = Path.Combine(Path.GetTempPath(), "CommentRapid.GitGuard." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repo = Directory.CreateDirectory(Path.Combine(root, "Outer")).FullName;
            var solution = Directory.CreateDirectory(Path.Combine(repo, "Solution")).FullName;
            var ignored = Directory.CreateDirectory(Path.Combine(solution, "Ignored")).FullName;
            Git(repo, "init", "-q");
            File.WriteAllText(Path.Combine(repo, ".gitignore"), "Ignored/\n");
            foreach (var name in new[] { "Clean.cs", "Stage [é].cs", "Unstaged file.cs", "Skip.cs" })
                File.WriteAllText(Path.Combine(solution, name), "// first version\n");

            Git(repo, "add", "--", "Solution", ".gitignore");
            Commit(repo);
            File.WriteAllText(Path.Combine(solution, "Stage [é].cs"), "// staged change\n");
            Git(repo, "--literal-pathspecs", "add", "--", "Solution/Stage [é].cs");
            File.WriteAllText(Path.Combine(solution, "Unstaged file.cs"), "// worktree change\n");
            File.WriteAllText(Path.Combine(solution, "-New file.cs"), "// new file\n");
            File.WriteAllText(Path.Combine(ignored, "Ignored.cs"), "// ignored file\n");
            Git(repo, "update-index", "--assume-unchanged", "--", "Solution/Skip.cs");
            File.WriteAllText(Path.Combine(solution, "Skip.cs"), "// hidden modification\n");

            var nested = Directory.CreateDirectory(Path.Combine(solution, "Nested")).FullName;
            Git(nested, "init", "-q");
            File.WriteAllText(Path.Combine(nested, "Child.cs"), "// nested commit\n");
            File.WriteAllText(Path.Combine(nested, "Clean.cs"), "// nested clean file\n");
            Git(nested, "add", "--", ".");
            Commit(nested);
            File.WriteAllText(Path.Combine(nested, "Child.cs"), "// nested worktree change\n");

            var index = Path.Combine(repo, ".git", "index");
            var indexTimestamp = File.GetLastWriteTimeUtc(index);
            var report = Inspect(solution, "Clean.cs", "Stage [é].cs", "Unstaged file.cs", "-New file.cs", "Ignored/Ignored.cs",
                "Skip.cs", "Nested/Child.cs", "Nested/Clean.cs");
            Require(report.DirtyPaths.ToHashSet(StringComparer.Ordinal).SetEquals(new[] { "Stage [é].cs", "Unstaged file.cs", "-New file.cs",
                "Ignored/Ignored.cs", "Nested/Child.cs" }), "staged, unstaged, untracked, ignored, and nested changes");
            Require(report.UncheckedPaths.SequenceEqual(new[] { "Skip.cs" }) && report.RequiresConfirmation,
                "clean files are clear and hidden changes require confirmation");
            Require(File.GetLastWriteTimeUtc(index) == indexTimestamp, "checking does not write the Git index");
            Require(!Inspect(solution, "Clean.cs", "Nested/Clean.cs").RequiresConfirmation, "clean targets are clear in a dirty worktree");

            var linked = Path.Combine(root, "Linked worktree");
            Git(repo, "worktree", "add", "--detach", "-q", linked);
            var linkedSolution = Path.Combine(linked, "Solution");
            File.WriteAllText(Path.Combine(linkedSolution, "Clean.cs"), "// linked worktree change\n");
            Require(Inspect(linkedSolution, "Clean.cs").DirtyPaths.SequenceEqual(new[] { "Clean.cs" }), "linked worktree discovery");

            var outside = Directory.CreateDirectory(Path.Combine(root, "No worktree")).FullName;
            File.WriteAllText(Path.Combine(outside, "NoGit.cs"), "// file outside a worktree\n");
            Require(Inspect(outside, "NoGit.cs").UncheckedPaths.SequenceEqual(new[] { "NoGit.cs" }), "targets outside Git require confirmation");
            Require(Inspect(solution, "../outside.cs").RequiresConfirmation, "out-of-solution targets cannot appear clean");
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    private static GitGuardReport Inspect(string root, params string[] paths) =>
        CommentGitGuard.InspectAsync(root, paths, CancellationToken.None).GetAwaiter().GetResult();

    private static void Commit(string repo) => Git(repo, "-c", "user.name=CommentRapid fixture", "-c", "user.email=fixture@example.invalid",
        "-c", "commit.gpgsign=false", "commit", "-qm", "Fixture files");

    private static void Git(string root, params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Git fixture.");
        var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        if (!process.WaitForExit(20_000))
        {
            process.Kill();
            throw new TimeoutException("Git fixture command timed out.");
        }

        Task.WaitAll(output, errors);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Git fixture command failed: " + arguments[0]);
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException("Git guard check failed: " + scenario + ".");
    }
}
