using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using Microsoft.Win32;

namespace GitHubUploader;

public partial class MainWindow : Window
{
    // Client ID вашего OAuth-приложения GitHub (Settings → Developer settings → OAuth Apps → New OAuth App,
    // включить «Enable Device Flow»). Можно вписать сюда один раз, чтобы не вставлять в окне каждый запуск.
    private const string DefaultClientId = "";

    private static readonly Regex RepoNameRx = new(@"^[A-Za-z0-9._-]{1,100}$");

    private readonly GitHubClient _github = new();
    private readonly ObservableCollection<SourceItem> _items = new();
    private CancellationTokenSource? _loginCts;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        FilesList.ItemsSource = _items;
        ClientIdBox.Text = DefaultClientId;
        Closing += (_, _) =>
        {
            _loginCts?.Cancel();
            _github.Dispose();
        };
        Log("Войдите в GitHub, добавьте файлы и папки, введите название и нажмите «Создать».");
    }

    // ---------- Вход ----------

    private async void BrowserLogin_Click(object sender, RoutedEventArgs e)
    {
        var clientId = ClientIdBox.Text.Trim();
        if (clientId.Length == 0)
        {
            MessageBox.Show(this,
                "Для входа через браузер нужен Client ID OAuth-приложения GitHub.\n\n" +
                "Создайте его: GitHub → Settings → Developer settings → OAuth Apps → New OAuth App " +
                "(адреса можно указать любые), включите «Enable Device Flow» и вставьте Client ID в поле.\n\n" +
                "Или войдите по токену — он не требует настройки.",
                "Нужен Client ID", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _loginCts?.Cancel();
        var cts = _loginCts = new CancellationTokenSource();
        try
        {
            SetStatus("Запрашиваю код у GitHub…");
            var info = await _github.StartDeviceFlowAsync(clientId, cts.Token);

            try
            {
                Clipboard.SetText(info.UserCode);
            }
            catch (COMException)
            {
                // Буфер обмена занят другой программой — код всё равно показан в окне.
            }

            if (info.VerificationUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo(info.VerificationUri) { UseShellExecute = true });

            SetStatus($"Введите код {info.UserCode} в браузере на {info.VerificationUri} (код уже скопирован)");
            Log($"Код для входа: {info.UserCode}");

            var token = await _github.WaitForTokenAsync(clientId, info, cts.Token);
            await FinishLoginAsync(token, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Пользователь начал другой вход или закрыл окно.
        }
        catch (Exception ex)
        {
            ShowLoginError(ex);
        }
    }

    private async void TokenLogin_Click(object sender, RoutedEventArgs e)
    {
        var token = TokenBox.Password.Trim();
        if (token.Length == 0)
        {
            MessageBox.Show(this,
                "Вставьте токен: GitHub → Settings → Developer settings → Personal access tokens → " +
                "Tokens (classic) → Generate new token, с правом «repo».",
                "Нужен токен", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _loginCts?.Cancel();
        try
        {
            SetStatus("Проверяю токен…");
            await FinishLoginAsync(token, CancellationToken.None);
        }
        catch (Exception ex)
        {
            ShowLoginError(ex);
        }
    }

    private async Task FinishLoginAsync(string token, CancellationToken ct)
    {
        var login = await _github.SignInAsync(token, ct);
        TokenBox.Clear();
        SetStatus($"Вы вошли как {login}");
        CreateBtn.IsEnabled = true;
        Log($"Вход выполнен: {login}");
    }

    private void ShowLoginError(Exception ex)
    {
        SetStatus("Вход не выполнен");
        Log("Ошибка входа: " + ex.Message);
        MessageBox.Show(this, ex.Message, "Не удалось войти", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------- Список файлов ----------

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Выберите файлы" };
        if (dlg.ShowDialog(this) == true)
            AddPaths(dlg.FileNames);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Multiselect = true, Title = "Выберите папки" };
        if (dlg.ShowDialog(this) == true)
            AddPaths(dlg.FolderNames);
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in FilesList.SelectedItems.Cast<SourceItem>().ToList())
            _items.Remove(item);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _items.Clear();

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!_busy && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            AddPaths(paths);
    }

    private void AddPaths(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            bool isDir = Directory.Exists(p);
            if (!isDir && !File.Exists(p))
                continue;

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
            if (_items.Any(i => string.Equals(i.FullPath, full, StringComparison.OrdinalIgnoreCase)))
                continue;

            _items.Add(new SourceItem(full, isDir));
        }
    }

    // ---------- Создание репозитория ----------

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var name = RepoNameBox.Text.Trim();
        if (!RepoNameRx.IsMatch(name) || name is "." or "..")
        {
            MessageBox.Show(this,
                "Название репозитория: только латинские буквы, цифры, дефис, подчёркивание и точка (до 100 символов).",
                "Проверьте название", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_items.Count == 0)
        {
            MessageBox.Show(this, "Добавьте хотя бы один файл или папку.", "Список пуст",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var items = _items.ToList();
        var description = DescriptionBox.Text.Trim();
        bool isPrivate = PrivateBox.IsChecked == true;
        bool flatten = FlattenBox.IsChecked == true;

        SetBusy(true);
        try
        {
            Log("Собираю список файлов…");
            var (entries, skipped) = await Task.Run(() => FileCollector.Collect(items, flatten));

            foreach (var s in skipped)
                Log("Пропущено: " + s);
            if (entries.Count == 0)
            {
                MessageBox.Show(this, "Нечего загружать: все файлы были пропущены (см. журнал).", "Список пуст",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            UploadProgress.Maximum = entries.Count;
            UploadProgress.Value = 0;

            var url = await UploadService.RunAsync(
                _github, name, description, isPrivate, entries,
                new Progress<int>(n => UploadProgress.Value = n),
                new Progress<string>(Log),
                CancellationToken.None);

            Log("Готово: " + url);
            var open = MessageBox.Show(this, $"Репозиторий создан, файлов загружено: {entries.Count}.\n\n{url}\n\nОткрыть в браузере?",
                "Готово", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (open == MessageBoxResult.Yes)
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("Ошибка: " + ex.Message);
            MessageBox.Show(this, ex.Message, "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ---------- Вспомогательное ----------

    private void SetBusy(bool busy)
    {
        _busy = busy;
        AccountBox.IsEnabled = !busy;
        FilesBox.IsEnabled = !busy;
        RepoBox.IsEnabled = !busy;
        CreateBtn.IsEnabled = !busy && _github.Login is not null;
    }

    private void SetStatus(string text) => AccountStatus.Text = text;

    private void Log(string text)
    {
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }
}
