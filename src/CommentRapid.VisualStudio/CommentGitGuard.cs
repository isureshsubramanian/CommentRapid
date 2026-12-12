using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CommentRapid.VisualStudio;

internal sealed class GitGuardReport
{
    public GitGuardReport(IReadOnlyList<string> dirtyPaths, IReadOnlyList<string> uncheckedPaths, string? unavailableReason)
    {
        DirtyPaths = dirtyPaths;
        UncheckedPaths = uncheckedPaths;
        UnavailableReason = unavailableReason;
    }

    public IReadOnlyList<string> DirtyPaths { get; }
    public IReadOnlyList<string> UncheckedPaths { get; }
    public string? UnavailableReason { get; }
    public bool RequiresConfirmation => DirtyPaths.Count != 0 || UncheckedPaths.Count != 0 || UnavailableReason is not null;
}

internal static class CommentGitGuard
{
    private const int MaximumArgumentsPerBatch = 16_000;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private static readonly bool IsWindows = Path.DirectorySeparatorChar == '\\';
    private static readonly StringComparer PathComparer = IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static Task<GitGuardReport> InspectAsync(string solutionRoot, IReadOnlyList<string> solutionRelativePaths, CancellationToken token) =>
        Task.Run(() => InspectCoreAsync(solutionRoot, solutionRelativePaths, token), token);

    private static async Task<GitGuardReport> InspectCoreAsync(string solutionRoot, IReadOnlyList<string> solutionPaths, CancellationToken token)
    {
        var dirty = new HashSet<string>(PathComparer);
        var uncheckedPaths = new HashSet<string>(PathComparer);
        var targets = new Dictionary<string, string>(PathComparer);
        var prefix = DirectoryPrefix(solutionRoot);
        int invalidPaths = 0;
        foreach (var target in solutionPaths)
        {
            token.ThrowIfCancellationRequested();
            if (TryTarget(prefix, target) is not string absolute)
            {
                invalidPaths++;
                continue;
            }

            string relative = absolute.Substring(prefix.Length).Replace('\\', '/');
            targets[relative] = absolute;
            uncheckedPaths.Add(relative);
        }

        if (targets.Count == 0)
            return Report(invalidPaths == 0 ? null : "Some target paths could not be checked.");

        var executable = FindGit();
        if (executable is null)
            return Report("Git is unavailable for checking the target files.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(CheckTimeout);
        var checkToken = deadline.Token;
        try
        {
            var markers = new Dictionary<string, string?>(PathComparer);
            var workTrees = new Dictionary<string, string?>(PathComparer);
            var requests = new Dictionary<string, List<GitTarget>>(PathComparer);
            foreach (var target in targets)
            {
                checkToken.ThrowIfCancellationRequested();
                var directory = Path.GetDirectoryName(target.Value)!;
                if (FindGitMarker(directory, markers, checkToken) is not string marker)
                    continue;

                if (!workTrees.TryGetValue(marker, out var workTree))
                {
                    workTree = await GetWorkTreeAsync(executable, marker, checkToken).ConfigureAwait(false);
                    workTrees.Add(marker, workTree);
                }

                if (workTree is null || !target.Value.StartsWith(workTree, PathComparison))
                    continue;

                string repoRelative = target.Value.Substring(workTree.Length).Replace('\\', '/');
                if (!requests.TryGetValue(workTree, out var files))
                    requests[workTree] = files = new List<GitTarget>();

                files.Add(new GitTarget(target.Key, repoRelative));
            }

            foreach (var request in requests)
            {
                foreach (var batch in Batches(request.Value))
                {
                    checkToken.ThrowIfCancellationRequested();
                    var pathspecs = string.Join(" ", batch.Select(target => QuoteArgument(target.RepositoryRelative)));
                    var status = await RunGitAsync(executable, request.Key,
                        "status --porcelain=v1 -z --untracked-files=all --ignored=traditional --no-renames --ignore-submodules=all -- " + pathspecs,
                        checkToken).ConfigureAwait(false);

                    if (ReadPaths(status, 3) is not HashSet<string> changed)
                        continue;

                    foreach (var target in batch)
                    {
                        if (changed.Contains(target.RepositoryRelative))
                        {
                            dirty.Add(target.SolutionRelative);
                            uncheckedPaths.Remove(target.SolutionRelative);
                        }
                    }

                    if (batch.All(target => changed.Contains(target.RepositoryRelative)))
                        continue;

                    // An empty status is not proof the path is tracked. The index flags also let
                    // us report targets whose local edits Git can suppress, such as skip-worktree.
                    var tracked = await RunGitAsync(executable, request.Key, "ls-files --cached -v -z -- " + pathspecs, checkToken)
                        .ConfigureAwait(false);
                    if (ReadPaths(tracked, 2, 'H') is not HashSet<string> checkedPaths)
                        continue;

                    foreach (var target in batch)
                    {
                        if (checkedPaths.Contains(target.RepositoryRelative))
                            uncheckedPaths.Remove(target.SolutionRelative);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return Report("The Git check timed out before checking every target.");
        }

        token.ThrowIfCancellationRequested();
        return Report(uncheckedPaths.Count + invalidPaths == 0 ? null : "Git could not verify every target file.");

        GitGuardReport Report(string? reason) => new GitGuardReport(
            dirty.OrderBy(path => path, PathComparer).ToArray(),
            uncheckedPaths.OrderBy(path => path, PathComparer).ToArray(), reason);
    }

    private static string? FindGitMarker(string directory, Dictionary<string, string?> cache, CancellationToken token)
    {
        var traversed = new List<string>();
        string? marker = null;
        try
        {
            for (string? current = directory; current is not null; current = Path.GetDirectoryName(current))
            {
                token.ThrowIfCancellationRequested();
                if (cache.TryGetValue(current, out marker))
                    break;

                traversed.Add(current);
                try
                {
                    File.GetAttributes(Path.Combine(current, ".git"));
                    marker = current;
                    break;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            marker = null;
        }

        foreach (var path in traversed)
            cache[path] = marker;

        return marker;
    }

    private static async Task<string?> GetWorkTreeAsync(string executable, string directory, CancellationToken token)
    {
        var output = await RunGitAsync(executable, directory, "rev-parse --show-toplevel", token).ConfigureAwait(false);
        if (output is null)
            return null;

        var root = output.TrimEnd('\r', '\n');
        try
        {
            return !string.IsNullOrEmpty(root) && Path.IsPathRooted(root) ? DirectoryPrefix(root) : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? TryTarget(string prefix, string relative)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Any(char.IsControl))
                return null;

            var absolute = Path.GetFullPath(Path.Combine(prefix, relative.Replace('/', Path.DirectorySeparatorChar)));
            return absolute.StartsWith(prefix, PathComparison) && absolute.Length > prefix.Length && !Directory.Exists(absolute)
                ? absolute : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string DirectoryPrefix(string directory) =>
        Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private static string? FindGit()
    {
        var name = IsWindows ? "git.exe" : "git";
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var directory = entry.Trim('"');
            try
            {
                if (!Path.IsPathRooted(directory) || (IsWindows && !IsWindowsAbsolutePath(directory)))
                    continue;

                var path = Path.GetFullPath(Path.Combine(directory, name));
                if (File.Exists(path))
                    return path;
            }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
        }

        return null;
    }

    private static bool IsWindowsAbsolutePath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ||
        path.StartsWith("//", StringComparison.Ordinal) || (path.Length >= 3 && path[1] == ':' && (path[2] is '\\' or '/'));

    private static IEnumerable<List<GitTarget>> Batches(List<GitTarget> targets)
    {
        var batch = new List<GitTarget>();
        int length = 0;
        foreach (var target in targets)
        {
            int targetLength = target.RepositoryRelative.Length * 2 + 3;
            if (length + targetLength > MaximumArgumentsPerBatch && batch.Count != 0)
            {
                yield return batch;
                batch = new List<GitTarget>();
                length = 0;
            }

            batch.Add(target);
            length += targetLength;
        }

        if (batch.Count != 0)
            yield return batch;
    }

    private static HashSet<string>? ReadPaths(string? output, int pathOffset, char? acceptedIndexFlag = null)
    {
        if (output is null)
            return null;

        var paths = new HashSet<string>(PathComparer);
        for (int position = 0; position < output.Length;)
        {
            int end = output.IndexOf('\0', position);
            if (end <= position + pathOffset || output[position + pathOffset - 1] != ' ')
                return null;

            if (!acceptedIndexFlag.HasValue || output[position] == acceptedIndexFlag.Value)
                paths.Add(output.Substring(position + pathOffset, end - position - pathOffset));

            position = end + 1;
        }

        return paths;
    }

    private static string QuoteArgument(string argument)
    {
        var quoted = new StringBuilder().Append('"');
        int backslashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            quoted.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes).Append(character);
            backslashes = 0;
        }

        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    private static async Task<string?> RunGitAsync(string executable, string workingDirectory, string command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            Arguments = "--no-pager --no-optional-locks --literal-pathspecs -c core.fsmonitor=false " + command,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        foreach (var variable in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE", "GIT_NAMESPACE",
            "GIT_GLOB_PATHSPECS", "GIT_NOGLOB_PATHSPECS", "GIT_ICASE_PATHSPECS" })
        {
            start.EnvironmentVariables.Remove(variable);
        }
        start.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";

        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult(true);
        try
        {
            if (!process.Start())
                return null;

            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            var finished = Task.WhenAll(exited.Task, output, errors);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(CommandTimeout);
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = deadline.Token.Register(() => stopped.TrySetResult(true));
            if (await Task.WhenAny(finished, stopped.Task).ConfigureAwait(false) != finished)
            {
                try { process.Kill(); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }

                // Releasing a cancelled process can fault the asynchronous pipe reads.
                _ = finished.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                token.ThrowIfCancellationRequested();
                return null;
            }

            await finished.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return process.ExitCode == 0 ? await output.ConfigureAwait(false) : null;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or DecoderFallbackException)
        {
            return null;
        }
    }

    private readonly struct GitTarget
    {
        public GitTarget(string solutionRelative, string repositoryRelative)
        {
            SolutionRelative = solutionRelative;
            RepositoryRelative = repositoryRelative;
        }

        public string SolutionRelative { get; }
        public string RepositoryRelative { get; }
    }
}
