using System.IO;
using System.Threading;

namespace GitHubUploader;

/// <summary>Элемент списка: выбранный пользователем файл или папка.</summary>
public sealed record SourceItem(string FullPath, bool IsDirectory)
{
    public override string ToString() => (IsDirectory ? "📁 " : "📄 ") + FullPath;
}

/// <summary>Файл, который попадёт в репозиторий. FullPath == null — пустой файл (.gitkeep для пустой папки).</summary>
public sealed record UploadEntry(string RepoPath, string? FullPath);

public static class FileCollector
{
    /// <summary>Файлы больше этого размера пропускаются (лимит GitHub — 100 МБ, плюс весь файл держится в памяти).</summary>
    public const long MaxFileSize = 50L * 1024 * 1024;

    /// <summary>
    /// Превращает выбранные файлы и папки в плоский список путей репозитория.
    /// Папки .git и ссылки/junction пропускаются; пустые папки получают файл .gitkeep, потому что Git не хранит пустые папки.
    /// </summary>
    public static (List<UploadEntry> Entries, List<string> Skipped) Collect(IReadOnlyList<SourceItem> items, bool flattenFolders)
    {
        var entries = new Dictionary<string, UploadEntry>(StringComparer.Ordinal);
        var skipped = new List<string>();

        void Add(string repoPath, string? fullPath)
        {
            if (!entries.TryAdd(repoPath, new UploadEntry(repoPath, fullPath)))
                throw new InvalidOperationException(
                    $"Два элемента попадают в один путь репозитория: «{repoPath}». Уберите один из них из списка.");
        }

        void AddFile(string file, string repoPath)
        {
            try
            {
                if (new FileInfo(file).Length > MaxFileSize)
                {
                    skipped.Add($"{repoPath} — больше {MaxFileSize / 1024 / 1024} МБ");
                    return;
                }
            }
            catch (IOException ex)
            {
                skipped.Add($"{file} — {ex.Message}");
                return;
            }
            Add(repoPath, file);
        }

        void WalkDir(string dir, string prefix)
        {
            string[] files;
            string[] subDirs;
            try
            {
                files = Directory.GetFiles(dir);
                subDirs = Directory.GetDirectories(dir)
                    .Where(d => !string.Equals(Path.GetFileName(d), ".git", StringComparison.OrdinalIgnoreCase))
                    .Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
                    .ToArray();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                skipped.Add($"{dir} — {ex.Message}");
                return;
            }

            if (files.Length == 0 && subDirs.Length == 0 && prefix.Length > 0)
            {
                Add(prefix + ".gitkeep", null);
                return;
            }

            foreach (var f in files)
                AddFile(f, prefix + Path.GetFileName(f));
            foreach (var d in subDirs)
                WalkDir(d, prefix + Path.GetFileName(d) + "/");
        }

        foreach (var item in items)
        {
            var name = Path.GetFileName(item.FullPath);
            if (!item.IsDirectory)
                AddFile(item.FullPath, name);
            else if (name.Length == 0)
                skipped.Add($"{item.FullPath} — корень диска целиком загрузить нельзя");
            else if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase))
                skipped.Add($"{item.FullPath} — служебная папка Git");
            else
                WalkDir(item.FullPath, flattenFolders ? "" : name + "/");
        }

        return (entries.Values.ToList(), skipped);
    }
}

public static class UploadService
{
    private const int Parallelism = 4;

    /// <summary>Создаёт репозиторий и заливает все файлы одним коммитом. Возвращает ссылку на репозиторий.</summary>
    public static async Task<string> RunAsync(
        GitHubClient github, string name, string description, bool isPrivate,
        IReadOnlyList<UploadEntry> entries, IProgress<int> blobProgress, IProgress<string> log,
        CancellationToken ct)
    {
        log.Report("Создаю репозиторий…");
        var repo = await github.CreateRepoAsync(name, description, isPrivate, ct);
        log.Report($"Репозиторий создан: {repo.HtmlUrl}");

        try
        {
            var head = await github.GetBranchHeadAsync(repo, ct);
            var baseTree = await github.GetCommitTreeAsync(repo, head, ct);

            log.Report($"Загружаю файлы ({entries.Count})…");
            var shas = new string[entries.Count];
            int done = 0;

            await Parallel.ForEachAsync(
                Enumerable.Range(0, entries.Count),
                new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct },
                async (i, token) =>
                {
                    var entry = entries[i];
                    byte[] data;
                    try
                    {
                        data = entry.FullPath is null
                            ? Array.Empty<byte>()
                            : await File.ReadAllBytesAsync(entry.FullPath, token);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new GitHubException($"Не удалось прочитать «{entry.FullPath}»: {ex.Message}");
                    }

                    shas[i] = await github.CreateBlobAsync(repo, data, token);
                    blobProgress.Report(Interlocked.Increment(ref done));
                });

            var files = entries.Select((e, i) => (Path: e.RepoPath, Sha: shas[i])).ToList();

            log.Report("Создаю коммит…");
            var tree = await github.CreateTreeAsync(repo, baseTree, files, ct);
            var commit = await github.CreateCommitAsync(repo, "Add files via GitHub Uploader", tree, head, ct);
            await github.UpdateBranchAsync(repo, commit, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new GitHubException(
                $"Репозиторий создан ({repo.HtmlUrl}), но загрузить файлы не удалось: {ex.Message}");
        }

        return repo.HtmlUrl;
    }
}
