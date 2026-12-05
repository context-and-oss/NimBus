using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FailureAgent.Runner;

/// <summary>The gate's decision on one Bash command.</summary>
/// <param name="Allowed">Whether the command may run; the agent's permission rules then decide.</param>
/// <param name="Reason">Why it was denied, naming the accepted form; null when allowed.</param>
public sealed record GateDecision(bool Allowed, string? Reason)
{
    /// <summary>No objection.</summary>
    public static GateDecision Allow { get; } = new(true, null);

    /// <summary>A denial with a reason for the agent.</summary>
    /// <param name="reason">Why, and what to do instead.</param>
    public static GateDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// The command gate: a Claude Code <c>PreToolUse</c> hook for Bash that the runner implements
/// itself. It permits one plain <c>cd</c>, <c>git</c> or <c>gh</c> command in one of a few exact
/// forms, inside the working directory, and denies everything else. The agent's Bash permission rules
/// match command prefixes only; this is what enforces the arguments.
/// </summary>
public static partial class CommandGate
{
    /// <summary>The first command-line argument that starts the runner in gate mode.</summary>
    public const string Mode = "gate";

    private const string AcceptedForms =
        "Accepted commands: cd <path>; git clone [--depth <n>] [--branch <name>] [--single-branch] <https-url> <destination>; "
        + "git checkout <branch>; git checkout -b <branch> [<start-point>]; git add -A; git add <path>...; git status [--short|--porcelain]; "
        + "git commit [-a] -m '<message>' or -F <file>; git push origin <branch>; "
        + "gh issue create [--repo <owner>/<repo>] [--title '<title>'] [--body '<text>' | --body-file <file>] [--label <label>]; "
        + "gh pr create --draft [--repo <owner>/<repo>] [--title '<title>'] [--body '<text>' | --body-file <file>] [--base <branch>] [--head <branch>] [--label <label>].";

    private const string CloneForm = "git clone [--depth <n>] [--branch <name>] [--single-branch] <https-url> <destination>";
    private const string CheckoutForm = "git checkout <branch>, or git checkout -b <branch> [<start-point>]";
    private const string AddForm = "git add -A, git add --all, or git add <path>...";
    private const string StatusForm = "git status [--short|--porcelain]";
    private const string CommitForm = "git commit [-a] -m '<message>' (repeatable) or git commit [-a] -F <file>";
    private const string PushForm = "git push origin <branch>";
    private const string IssueForm = "gh issue create [--repo <owner>/<repo>] [--title '<title>'] [--body '<text>' | --body-file <file>] [--label <label>]";
    private const string PullRequestForm = "gh pr create --draft [--repo <owner>/<repo>] [--title '<title>'] [--body '<text>' | --body-file <file>] [--base <branch>] [--head <branch>] [--label <label>]";

    private static readonly Option[] CloneOptions =
    [
        new("depth", Kind.Number, "--depth"),
        new("branch", Kind.Branch, "--branch", "-b"),
        new("single-branch", Kind.Flag, "--single-branch"),
    ];

    private static readonly Option[] CheckoutOptions = [new("b", Kind.Branch, "-b")];

    private static readonly Option[] AddOptions = [new("all", Kind.Flag, "-A", "--all")];

    private static readonly Option[] StatusOptions = [new("short", Kind.Flag, "--short"), new("porcelain", Kind.Flag, "--porcelain")];

    private static readonly Option[] CommitOptions =
    [
        new("m", Kind.Value, "-m") { Repeatable = true },
        new("F", Kind.Path, "-F"),
        new("all", Kind.Flag, "-a", "--all"),
    ];

    private static readonly Option[] IssueOptions =
    [
        new("repo", Kind.Repository, "--repo", "-R"),
        new("title", Kind.Value, "--title", "-t"),
        new("body", Kind.Value, "--body", "-b"),
        new("body-file", Kind.Path, "--body-file", "-F"),
        new("label", Kind.Value, "--label", "-l") { Repeatable = true },
    ];

    private static readonly Option[] PullRequestOptions =
    [
        .. IssueOptions,
        new("draft", Kind.Flag, "--draft"),
        new("base", Kind.Branch, "--base", "-B"),
        new("head", Kind.Branch, "--head", "-H"),
    ];

    private enum Kind
    {
        Flag,
        Value,
        Path,
        Branch,
        Number,
        Repository,
    }

    private enum Repository
    {
        None,
        Real,
        NotADirectory,
    }

    /// <summary>
    /// Runs the gate as a hook: reads the hook's JSON from <paramref name="input"/>, and returns 0
    /// with no output when it has no objection, or 2 with a one-line reason on <paramref name="error"/>.
    /// Input it cannot parse is denied.
    /// </summary>
    /// <param name="input">The hook input (<c>tool_input.command</c> and <c>cwd</c>).</param>
    /// <param name="error">Where the reason goes; Claude Code shows it to the agent.</param>
    /// <param name="workingDirectory">The agent's working directory, from the hook's command line.</param>
    public static int RunHook(TextReader input, TextWriter error, string? workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(error);
        GateDecision decision;
#pragma warning disable CA1031 // Any failure must deny the call, never let it through.
        try
        {
            decision = Decide(input.ReadToEnd(), workingDirectory);
        }
        catch (Exception exception)
        {
            decision = GateDecision.Deny($"The command gate failed ({exception.GetType().Name}), so the command is denied.");
        }
#pragma warning restore CA1031

        if (decision.Allowed)
            return 0;
        error.WriteLine(OneLine(decision.Reason ?? "Denied by the command gate."));
        return 2;
    }

    /// <summary>Decides whether the agent may run <paramref name="command"/>.</summary>
    /// <param name="command">The Bash command text exactly as the agent sent it.</param>
    /// <param name="cwd">The shell's current directory when the command would run.</param>
    /// <param name="workingDirectory">The agent's working directory; nothing may leave it.</param>
    public static GateDecision Evaluate(string command, string cwd, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(cwd);
        ArgumentNullException.ThrowIfNull(workingDirectory);

        if (!Path.IsPathFullyQualified(workingDirectory) || PathRules.Resolve(workingDirectory) is not { } work)
            return GateDecision.Deny("The command gate has no usable working directory.");
        if (!Path.IsPathFullyQualified(cwd) || PathRules.Resolve(cwd) is not { } here || !PathRules.IsSameOrBeneath(here, work))
            return GateDecision.Deny($"Commands run only inside the working directory {work}. Run cd <path> to a directory inside it.");
        if (PathRules.HasGitSegment(Path.GetRelativePath(work, here)))
            return GateDecision.Deny("Commands may not run inside a .git directory. Run cd to the repository's top directory.");

        var words = Tokenize(command, out var problem);
        if (words is null)
            return GateDecision.Deny(problem!);
        if (words.Count == 0)
            return GateDecision.Deny("The command is empty. " + AcceptedForms);

        return words[0] switch
        {
            "cd" => ChangeDirectory(words, here, work),
            "git" => Git(words, here, work),
            "gh" => GitHub(words, here, work),
            var first when first.Contains('=', StringComparison.Ordinal) => GateDecision.Deny("Leading variable assignments are not allowed. " + AcceptedForms),
            var first when first.Contains('/', StringComparison.Ordinal) || first.Contains('\\', StringComparison.Ordinal)
                => GateDecision.Deny($"Run commands by name, not by path ({first}). " + AcceptedForms),
            var first => GateDecision.Deny($"{first} is not an allowed command. " + AcceptedForms),
        };
    }

    private static GateDecision Decide(string json, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
            return GateDecision.Deny("The command gate was started without the working directory.");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return GateDecision.Deny("The command gate could not parse the hook input, so the command is denied.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("tool_input", out var toolInput) || toolInput.ValueKind != JsonValueKind.Object
                || !toolInput.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("cwd", out var cwd) || cwd.ValueKind != JsonValueKind.String)
            {
                return GateDecision.Deny("The hook input has no command or cwd, so the command is denied.");
            }

            return Evaluate(command.GetString()!, cwd.GetString()!, workingDirectory);
        }
    }

    private static GateDecision ChangeDirectory(List<string> words, string here, string work)
    {
        if (words.Count != 2 || words[1].StartsWith('-'))
            return GateDecision.Deny("Accepted: cd <path>, with exactly one path inside the working directory.");
        return CheckPath(words[1], here, work) is { } problem ? GateDecision.Deny(problem) : GateDecision.Allow;
    }

    private static GateDecision Git(List<string> words, string here, string work)
    {
        if (words.Count < 2)
            return GateDecision.Deny(AcceptedForms);
        if (words[1].StartsWith('-'))
            return GateDecision.Deny($"Options before the git subcommand ({words[1]}) are not allowed. " + AcceptedForms);

        var repository = FindRepository(here, work, out var entry);
        if (repository == Repository.NotADirectory)
            return GateDecision.Deny($"The .git entry {entry} is not a real directory, so git and gh do not run here.");
        if (repository == Repository.None && words[1] != "clone")
            return GateDecision.Deny("Run this inside a repository you cloned into the working directory (cd <clone>). git clone and gh issue create may run elsewhere.");

        return words[1] switch
        {
            "clone" => Clone(words, here, work),
            "checkout" => Checkout(words),
            "add" => Add(words, here, work),
            "status" => Parse(words, 2, StatusOptions, StatusForm, here, work, out var status, out var problem) is false
                ? GateDecision.Deny(problem!)
                : status.Positionals.Count == 0 ? GateDecision.Allow : GateDecision.Deny("Accepted: " + StatusForm + "."),
            "commit" => Commit(words, here, work),
            "push" => Push(words),
            var other => GateDecision.Deny($"git {other} is not allowed. " + AcceptedForms),
        };
    }

    private static GateDecision Clone(List<string> words, string here, string work)
    {
        if (!Parse(words, 2, CloneOptions, CloneForm, here, work, out var parsed, out var problem))
            return GateDecision.Deny(problem!);
        if (parsed.Positionals.Count < 2)
            return GateDecision.Deny($"git clone must name its destination path: {CloneForm}. Add a destination directory inside the working directory.");
        if (parsed.Positionals.Count > 2)
            return GateDecision.Deny($"Accepted: {CloneForm}, with exactly one URL and one destination.");
        if (!CloneUrl().IsMatch(parsed.Positionals[0]))
            return GateDecision.Deny($"The clone URL must be https://<host>[:<port>]/<path> with no user information, query or fragment. Accepted: {CloneForm}.");
        return CheckPath(parsed.Positionals[1], here, work) is { } pathProblem ? GateDecision.Deny(pathProblem) : GateDecision.Allow;
    }

    private static GateDecision Checkout(List<string> words)
    {
        if (!Parse(words, 2, CheckoutOptions, CheckoutForm, string.Empty, string.Empty, out var parsed, out var problem))
            return GateDecision.Deny(problem!);
        var allowed = parsed.Values.ContainsKey("b") ? parsed.Positionals.Count <= 1 : parsed.Positionals.Count == 1;
        if (!allowed || parsed.Positionals.Any(p => !IsBranch(p)))
            return GateDecision.Deny($"Accepted: {CheckoutForm}. A branch name holds letters, digits, '.', '_', '/' and '-'.");
        return GateDecision.Allow;
    }

    private static GateDecision Add(List<string> words, string here, string work)
    {
        if (!Parse(words, 2, AddOptions, AddForm, here, work, out var parsed, out var problem))
            return GateDecision.Deny(problem!);
        var all = parsed.Values.ContainsKey("all");
        if (all == (parsed.Positionals.Count > 0))
            return GateDecision.Deny($"Accepted: {AddForm}.");
        foreach (var path in parsed.Positionals)
        {
            if (CheckPath(path, here, work) is { } pathProblem)
                return GateDecision.Deny(pathProblem);
        }

        return GateDecision.Allow;
    }

    private static GateDecision Commit(List<string> words, string here, string work)
    {
        if (!Parse(words, 2, CommitOptions, CommitForm, here, work, out var parsed, out var problem))
            return GateDecision.Deny(problem!);
        if (!parsed.Values.ContainsKey("m") && !parsed.Values.ContainsKey("F"))
            return GateDecision.Deny($"git commit needs a message. Accepted: {CommitForm}.");
        if (parsed.Positionals.Count > 0)
            return GateDecision.Deny($"git commit takes no paths; stage them with git add. Accepted: {CommitForm}.");
        return GateDecision.Allow;
    }

    private static GateDecision Push(List<string> words)
    {
        if (words.Count != 4 || words[2] != "origin" || !IsBranch(words[3]))
            return GateDecision.Deny($"Accepted: {PushForm}, with exactly one branch name and no options.");
        return GateDecision.Allow;
    }

    private static GateDecision GitHub(List<string> words, string here, string work)
    {
        var issue = words.Count >= 3 && words[1] == "issue" && words[2] == "create";
        var pullRequest = words.Count >= 3 && words[1] == "pr" && words[2] == "create";
        if (!issue && !pullRequest)
            return GateDecision.Deny("Only gh issue create and gh pr create --draft are allowed. " + AcceptedForms);

        var repository = FindRepository(here, work, out var entry);
        if (repository == Repository.NotADirectory)
            return GateDecision.Deny($"The .git entry {entry} is not a real directory, so git and gh do not run here.");
        if (repository == Repository.None && pullRequest)
            return GateDecision.Deny("Run gh pr create inside a repository you cloned into the working directory (cd <clone>).");

        var form = issue ? IssueForm : PullRequestForm;
        if (!Parse(words, 3, issue ? IssueOptions : PullRequestOptions, form, here, work, out var parsed, out var problem))
            return GateDecision.Deny(problem!);
        if (parsed.Positionals.Count > 0)
            return GateDecision.Deny($"Accepted: {form}, with no other arguments.");
        if (pullRequest && !parsed.Values.ContainsKey("draft"))
            return GateDecision.Deny($"Pull requests are drafts only. Accepted: {form}.");
        return GateDecision.Allow;
    }

    private static bool Parse(
        List<string> words, int start, IReadOnlyList<Option> options, string form, string here, string work,
        out Parsed parsed, out string? problem)
    {
        parsed = new Parsed();
        problem = null;
        for (var i = start; i < words.Count; i++)
        {
            var word = words[i];
            if (!word.StartsWith('-'))
            {
                parsed.Positionals.Add(word);
                continue;
            }

            var name = word;
            string? inline = null;
            var equals = word.IndexOf('=', StringComparison.Ordinal);
            if (word.StartsWith("--", StringComparison.Ordinal) && equals > 2)
            {
                name = word[..equals];
                inline = word[(equals + 1)..];
            }

            var option = options.FirstOrDefault(o => o.Names.Contains(name, StringComparer.Ordinal));
            if (option is null)
            {
                problem = $"{(name == "--" ? "'--'" : "The option " + name)} is not accepted here. Accepted: {form}.";
                return false;
            }

            string value;
            if (option.Kind == Kind.Flag)
            {
                if (inline is not null)
                {
                    problem = $"{name} takes no value. Accepted: {form}.";
                    return false;
                }

                value = string.Empty;
            }
            else if (inline is not null)
            {
                value = inline;
            }
            else if (i + 1 < words.Count)
            {
                value = words[++i];
            }
            else
            {
                problem = $"{name} needs a value. Accepted: {form}.";
                return false;
            }

            if (option.Kind != Kind.Flag && value.StartsWith('-'))
            {
                problem = $"The value of {name} may not start with '-'. Accepted: {form}.";
                return false;
            }

            var valueProblem = option.Kind switch
            {
                Kind.Branch when !IsBranch(value) => $"{name} takes a branch name of letters, digits, '.', '_', '/' and '-'.",
                Kind.Number when !Number().IsMatch(value) => $"{name} takes a number.",
                Kind.Repository when !OwnerRepository().IsMatch(value) => $"{name} takes <owner>/<repo>.",
                Kind.Path => CheckPath(value, here, work),
                _ => null,
            };
            if (valueProblem is not null)
            {
                problem = valueProblem;
                return false;
            }

            if (parsed.Values.TryGetValue(option.Key, out var values))
            {
                if (!option.Repeatable)
                {
                    problem = $"{name} may be given only once. Accepted: {form}.";
                    return false;
                }

                values.Add(value);
            }
            else
            {
                parsed.Values[option.Key] = [value];
            }
        }

        return true;
    }

    private static string? CheckPath(string path, string here, string work)
    {
        if (path.Length == 0 || path.Any(c => c is < ' ' or > '~'))
            return "A path argument must be printable ASCII.";
        if (PathRules.HasGitSegment(path))
            return $"The path {path} names a .git directory, which the agent may not use.";
        if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
            return $"The path {path} must be relative or fully qualified.";

        // Not Path.GetFullPath: it drops "link/.." as text, while the file system follows the link
        // first, so "link/../x" is beside the link's target and not beside the link.
        var written = Path.IsPathFullyQualified(path) ? path : Path.Combine(here, path);

        // Two readings, and both must stay inside. Programs that open the path as written (gh
        // --body-file, git commit -F) get the first. A shell's cd and anything that tidies the path
        // before opening it get the second, which is the text form with its links then followed.
        string?[] readings = [PathRules.Resolve(written), PathRules.Resolve(Path.GetFullPath(written))];
        foreach (var resolved in readings)
        {
            if (resolved is null)
                return $"The path {path} goes through a dangling or looping symbolic link.";
            if (!PathRules.IsSameOrBeneath(resolved, work))
                return $"The path {path} is outside the working directory {work}.";
            if (PathRules.HasGitSegment(Path.GetRelativePath(work, resolved)))
                return $"The path {path} leads into a .git directory, which the agent may not use.";
        }

        return null;
    }

    private static Repository FindRepository(string here, string work, out string entry)
    {
        var directory = here;
        while (true)
        {
            entry = Path.Combine(directory, ".git");
            if (new FileInfo(entry).LinkTarget is not null)
                return Repository.NotADirectory;
            if (Directory.Exists(entry))
                return Repository.Real;
            if (File.Exists(entry))
                return Repository.NotADirectory;
            if (PathRules.IsSameOrBeneath(work, directory) || Path.GetDirectoryName(directory) is not { } parent)
                return Repository.None;
            directory = parent;
        }
    }

    private static bool IsBranch(string value) => !value.StartsWith('-') && BranchName().IsMatch(value);

    /// <summary>
    /// Splits the command into words like a POSIX shell would, or returns null when it is anything
    /// other than one simple command with plain words, single quotes and inert double quotes.
    /// </summary>
    private static List<string>? Tokenize(string text, out string? problem)
    {
        problem = null;
        var words = new List<string>();
        StringBuilder? word = null;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is ' ' or '\t')
            {
                if (word is not null)
                    words.Add(word.ToString());
                word = null;
                i++;
                continue;
            }

            word ??= new StringBuilder();
            if (c is '\'' or '"')
            {
                var end = text.IndexOf(c, i + 1);
                if (end < 0)
                {
                    problem = "The command has an unterminated quote. " + ShellHint(text);
                    return null;
                }

                var quoted = text[(i + 1)..end];
                if (c == '"' && quoted.IndexOfAny(['$', '`', '\\']) >= 0)
                {
                    problem = "Double quotes may not contain $, backticks or backslashes; use single quotes for literal text. " + ShellHint(text);
                    return null;
                }

                if (quoted.Any(q => q is (< ' ' and not '\n' and not '\t') or '\u007f'))
                {
                    problem = "The command contains control characters. " + ShellHint(text);
                    return null;
                }

                word.Append(quoted);
                i = end + 1;
                continue;
            }

            var tilde = c == '~' && (word.Length == 0 || word[^1] is '=' or ':');
            if (!IsPlain(c) || tilde)
            {
                problem = Describe(c) + " " + ShellHint(text);
                return null;
            }

            word.Append(c);
            i++;
        }

        if (word is not null)
            words.Add(word.ToString());
        return words;
    }

    private static bool IsPlain(char c)
        => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
            or '-' or '_' or '.' or '/' or ':' or '=' or '@' or '%' or '+' or ',' or '~';

    private static string Describe(char c) => c switch
    {
        '\n' or '\r' => "Run one command per call: newlines outside quotes are not allowed.",
        ';' or '&' or '|' => "Run one command per call: separators and pipes are not allowed.",
        '<' or '>' => "Redirections and heredocs are not allowed.",
        '$' or '`' => "Variables and command substitution are not allowed.",
        '*' or '?' or '[' or ']' or '{' or '}' => "Glob and brace patterns are not allowed.",
        '\\' => "Backslash escapes are not allowed; use single quotes.",
        '~' => "Tilde expansion is not allowed.",
        _ => $"The character '{(c is >= ' ' and <= '~' ? c.ToString() : $"U+{(int)c:X4}")}' is not allowed outside quotes.",
    };

    private static string ShellHint(string text)
    {
        var hint = "Only one plain command with literal arguments is allowed; quote text with single quotes.";
        if (text.Contains("commit", StringComparison.Ordinal))
            hint += " For a commit message use -m '<message>' or -F <file>.";
        else if (text.StartsWith("gh", StringComparison.Ordinal))
            hint += " For a body use --body '<text>' or --body-file <file>.";
        return hint + " " + AcceptedForms;
    }

    private static string OneLine(string text) => text.ReplaceLineEndings(" ");

    [GeneratedRegex(@"^https://[A-Za-z0-9._~%-]+(:[0-9]{1,5})?/[A-Za-z0-9._~%/-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex CloneUrl();

    [GeneratedRegex(@"^[A-Za-z0-9._/-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex BranchName();

    [GeneratedRegex(@"^[0-9]{1,9}$", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    [GeneratedRegex(@"^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnerRepository();

    private sealed record Option(string Key, Kind Kind, params string[] Names)
    {
        public bool Repeatable { get; init; }
    }

    private sealed class Parsed
    {
        public Dictionary<string, List<string>> Values { get; } = new(StringComparer.Ordinal);

        public List<string> Positionals { get; } = [];
    }
}

/// <summary>Path containment and symbolic-link resolution shared by the gate and the runner.</summary>
internal static class PathRules
{
    private static readonly StringComparison Comparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// The path as the file system reaches it. Components are taken in order, and an existing
    /// symbolic link is followed before the components after it apply, so a <c>..</c> after a link
    /// is the parent of the link's target, not of the directory holding the link. Components that
    /// do not exist are kept as written. Null for a dangling or looping link, and for a path that
    /// is not fully qualified.
    /// </summary>
    /// <remarks>
    /// The path must not be passed through <see cref="Path.GetFullPath(string)"/> first: that
    /// removes <c>link/..</c> as text, which is the reading this method exists to avoid.
    /// </remarks>
    public static string? Resolve(string fullPath, int depth = 0)
    {
        if (depth > 32 || !Path.IsPathFullyQualified(fullPath))
            return null;
        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        var parts = fullPath[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        // Holds no link and no "." or ".." at any point, so its parent as text is its parent on disk.
        var current = root;
        foreach (var part in parts)
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var next = Path.Combine(current, part);
            string? target;
            try
            {
                target = new FileInfo(next).LinkTarget;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }

            if (target is null)
            {
                // A real entry, or one that does not exist: nothing beneath a missing directory can
                // be a link, so the rest is kept as written and ".." steps back out of it as text.
                current = next;
                continue;
            }

            // The target is resolved the same way, from the directory that holds the link.
            var resolved = Resolve(Path.IsPathFullyQualified(target) ? target : Path.Combine(current, target), depth + 1);
            if (resolved is null || (!File.Exists(resolved) && !Directory.Exists(resolved)))
                return null;
            current = resolved;
        }

        return current;
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="directory"/> or beneath it; both full paths.</summary>
    public static bool IsSameOrBeneath(string path, string directory)
    {
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var d = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(p, d, Comparison))
            return true;
        var prefix = d.EndsWith(Path.DirectorySeparatorChar) ? d : d + Path.DirectorySeparatorChar;
        return p.StartsWith(prefix, Comparison);
    }

    /// <summary>
    /// Whether a segment of <paramref name="path"/> is <c>.git</c>, ignoring case and trailing dots
    /// and spaces, or the short name <c>git~1</c>.
    /// </summary>
    public static bool HasGitSegment(string path)
        => path.Split(['/', '\\']).Any(segment =>
            string.Equals(segment.TrimEnd('.', ' '), ".git", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment, "git~1", StringComparison.OrdinalIgnoreCase));
}
