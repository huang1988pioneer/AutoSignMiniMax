using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace MiniMaxFlow;

public partial class MainWindow : Window
{
    private const string MiniMaxUrl = "https://agent.minimax.io/";
    private readonly string _workspace = FindWorkspace();
    private readonly GitHubActionsService _githubActions = new();
    private readonly Dictionary<int, TextBox> _aliasInputs = new();
    private readonly Dictionary<int, TextBox> _copyInputs = new();
    private readonly Dictionary<int, string> _copyOverrides = LoadNames(CopyFile, new());
    private readonly Dictionary<int, string> _accountAliases = LoadAccountAliases();
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private bool _loginInProgress;
    private bool _readingSchedule;
    private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromMinutes(1) };

    public MainWindow()
    {
        InitializeComponent();
        Navigation.SelectionChanged += (_, _) => ShowSelectedPage();
        SizeChanged += (_, e) => UpdateLayoutForWidth(e.NewSize.Width);
        UpdateLayoutForWidth(Width);
        AccountComboBox.ItemsSource = DesktopAccounts.Numbers.Select(number => $"帳號 {number:00}").ToArray();
        EndAccountBox.ItemsSource = new[] { "最後一個已設定帳號" }
            .Concat(DesktopAccounts.Numbers.Select(n => $"帳號 {n:00}")).ToArray();
        EndAccountBox.SelectedIndex = 0;
        LoginModeBox.SelectionChanged += (_, _) => UpdateLoginMode();
        AccountComboBox.SelectionChanged += (_, _) => UpdateSecretName();
        _scheduleTimer.Tick += async (_, _) =>
        {
            if (DashboardView.IsVisible) await RefreshScheduleAsync();
        };
        Opened += async (_, _) =>
        {
            _scheduleTimer.Start();
            await RefreshScheduleAsync();
        };
        Closed += (_, _) =>
        {
            _scheduleTimer.Stop();
            _lifetimeCancellation.Cancel();
        };
        BuildAliasList();
        UpdateSecretName();
    }

    private int AccountNumber => DesktopAccounts.Numbers[AccountComboBox.SelectedIndex];
    private string StateFile => Path.Combine(_workspace, $"auth-{AccountNumber:00}.json");
    private string LegacyStateFile => Path.Combine(_workspace, $"auth-{AccountNumber}.json");
    private string SecretName => $"MINIMAX_STORAGE_STATE_B64_{AccountNumber}";
    private string AccountNameVariable => $"MINIMAX_ACCOUNT_NAME_{AccountNumber}";
    private string? AccountAlias => _accountAliases.GetValueOrDefault(AccountNumber);

    private void UpdateSecretName()
    {
        SecretNameText.Text = SecretName;
        AccountAliasText.Text = AccountAlias ?? string.Empty;
        AccountAliasText.IsVisible = !string.IsNullOrWhiteSpace(AccountAlias);
        CopyAliasButton.IsVisible = CopyAccount.Length > 0;
        ToolTip.SetTip(CopyAliasButton, CopyAccount);
        var existingStateFile = ExistingStateFile();
        ResultText.Text = existingStateFile is null
            ? "登入完成並關閉瀏覽器後，讀取 auth-NN.json 並複製 Base64 至剪貼簿。"
            : $"已找到 {Path.GetFileName(existingStateFile)}。可直接讀取並複製 Base64 至剪貼簿。";
        CopyStateButton.IsEnabled = existingStateFile is not null;
        PublishActionsButton.IsEnabled = existingStateFile is not null;
        CopySecretNameButton.IsEnabled = false;
    }

    private enum LoginMode { Stay, Advance, Continuous }
    private LoginMode Mode => (LoginMode)LoginModeBox.SelectedIndex;
    private bool _stopAfterCurrent;
    private bool _previousAutoSync;

    private void UpdateLoginMode()
    {
        var continuous = Mode == LoginMode.Continuous;
        BatchOptions.IsVisible = BatchHint.IsVisible = continuous;
        if (continuous)
        {
            _previousAutoSync = AutoPublishActionsCheckBox.IsChecked == true;
            AutoPublishActionsCheckBox.IsChecked = true;
        }
        else if (!AutoPublishActionsCheckBox.IsEnabled)
        {
            AutoPublishActionsCheckBox.IsChecked = _previousAutoSync;
        }
        AutoPublishActionsCheckBox.IsEnabled = !continuous;
    }

    private void StopBatchButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _stopAfterCurrent = true;
        StopBatchButton.IsEnabled = false;
        SetStatus("完成目前帳號後將停止，不會再開啟下一個瀏覽器。");
    }

    private async void RunFlowButton_OnClick(object? sender, RoutedEventArgs e) =>
        await RunLoginFlowAsync(syncExisting: false);

    private async void PublishActionsButton_OnClick(object? sender, RoutedEventArgs e) =>
        await RunLoginFlowAsync(syncExisting: true);

    private async Task RunLoginFlowAsync(bool syncExisting)
    {
        if (_loginInProgress) return;
        var mode = Mode;
        var continuous = mode == LoginMode.Continuous;
        var lastIndex = continuous && EndAccountBox.SelectedIndex > 0
            ? EndAccountBox.SelectedIndex - 1 : DesktopAccounts.Numbers.Count - 1;
        if (lastIndex < AccountComboBox.SelectedIndex)
        {
            SetStatus("結束帳號不能早於目前帳號，請重新選擇登入範圍。");
            return;
        }

        _loginInProgress = true;
        _stopAfterCurrent = false;
        StopBatchButton.IsVisible = continuous;
        StopBatchButton.IsEnabled = true;
        AccountComboBox.IsEnabled = LoginModeBox.IsEnabled = EndAccountBox.IsEnabled = false;
        RunFlowButton.IsEnabled = AutoPublishActionsCheckBox.IsEnabled = false;
        AliasListPanel.IsEnabled = false;
        var token = _lifetimeCancellation.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                PublishActionsButton.IsEnabled = CopyStateButton.IsEnabled = CopySecretNameButton.IsEnabled = false;
                if (!syncExisting)
                {
                    await CaptureLoginAsync(continuous, token);
                    if (!continuous && AutoPublishActionsCheckBox.IsChecked != true) return;
                }
                syncExisting = false;
                var completed = AccountNumber;
                RunFlowButton.Content = "正在同步…";
                if (!await PublishCurrentStateToActionsAsync() || token.IsCancellationRequested) return;

                var next = AccountComboBox.SelectedIndex + 1;
                while (continuous && next <= lastIndex && CopyAddress(DesktopAccounts.Numbers[next]).Length == 0)
                    next++;
                if (mode == LoginMode.Stay || _stopAfterCurrent || next > lastIndex)
                {
                    var message = _stopAfterCurrent ? "連續登入已停止。" :
                        continuous ? "已完成所選範圍。" : next > lastIndex ? "這是最後一個帳號。" : "";
                    SetStatus($"帳號 {completed:00} 已同步至 GitHub Actions。{message}");
                    return;
                }

                AccountComboBox.SelectedIndex = next;
                SetStatus($"帳號 {completed:00} 已同步至 GitHub Actions，已切換到帳號 {AccountNumber:00}。");
                if (!continuous) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            SetStatus($"帳號 {AccountNumber:00} 流程已停止：{exception.Message}");
            ResultText.Text = "本次登入未同步，請修正問題後重試。";
        }
        finally
        {
            _loginInProgress = false;
            if (!token.IsCancellationRequested)
            {
                StopBatchButton.IsVisible = false;
                PublishActionsButton.IsEnabled = CopyStateButton.IsEnabled = ExistingStateFile() is not null;
                AccountComboBox.IsEnabled = LoginModeBox.IsEnabled = EndAccountBox.IsEnabled = true;
                AutoPublishActionsCheckBox.IsEnabled = !continuous;
                AliasListPanel.IsEnabled = RunFlowButton.IsEnabled = true;
                RunFlowButton.Content = "開始登入並建立狀態";
            }
        }
    }

    private async Task CaptureLoginAsync(bool continuous, CancellationToken token)
    {
        RunFlowButton.Content = "正在開啟瀏覽器…";
        var address = CopyAccount;
        if (continuous && address.Length == 0)
            throw new InvalidOperationException("請先設定起始帳號的別名或複製內容。");
        var copyStatus = await CopyAccountAsync(continuous);
        SetStatus($"帳號 {AccountNumber:00}：{copyStatus} 正在準備登入瀏覽器。");
        await EnsurePlaywrightAsync(token);
        var browser = await ChooseLoginBrowserAsync(token);
        var pending = Path.Combine(_workspace, Path.GetRandomFileName());
        try
        {
            await RunProcessAsync(
                NodeCommandPath("node"),
                [Path.Combine(BundledLogin ?? Path.Combine(_workspace, "scripts"), "capture-login.mjs"), MiniMaxUrl, pending, browser.Channel ?? "chromium"],
                _workspace,
                onOutputLine: line =>
                {
                    if (line != "READY") return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        RunFlowButton.Content = "請在瀏覽器完成登入，然後關閉視窗";
                        SetStatus($"{copyStatus} {browser.DisplayName} 已開啟。完成登入後請關閉該視窗。");
                    });
                },
                cancellationToken: token);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(pending)) throw new InvalidOperationException("未取得登入狀態。");
            File.Move(pending, StateFile, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
        ResultText.Text = $"已建立 {Path.GetFileName(StateFile)}。可同步至 GitHub Actions 或讀取並複製登入狀態。";
        SetStatus("登入狀態檔已建立。");
    }

    private string CopyAddress(int number) =>
        AccountCopy.Format(_accountAliases.GetValueOrDefault(number), _copyOverrides.GetValueOrDefault(number));

    private string CopyAccount => CopyAddress(AccountNumber);

    private async void CopyAliasButton_OnClick(object? sender, RoutedEventArgs e) =>
        SetStatus(await CopyAccountAsync());

    private async Task<string> CopyAccountAsync(bool required = false)
    {
        var alias = CopyAccount;
        if (string.IsNullOrWhiteSpace(alias)) return "未設定帳號，剪貼簿未變更。";
        try
        {
            var clipboard = Clipboard ?? throw new InvalidOperationException("無法使用系統剪貼簿。");
            await clipboard.SetTextAsync(alias);
            return $"已複製帳號 {alias}。";
        }
        catch (Exception exception) when (!required)
        {
            return $"複製帳號失敗：{exception.Message}";
        }
    }

    private async void CopySecretNameButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is { } clipboard) await clipboard.SetTextAsync(SecretName);
        StatusText.Text = $"已複製 {SecretName}。";
    }

    private async void TriggerClaimButton_OnClick(object? sender, RoutedEventArgs e)
    {
        TriggerClaimButton.IsEnabled = false;
        RefreshDashboardButton.IsEnabled = false;
        DashboardStatusText.Text = "正在送出 GitHub Actions 手動執行請求…";
        try
        {
            await _githubActions.TriggerClaimAsync();
            DashboardStatusText.Text = "已觸發每日簽到 workflow。啟動後按「更新執行結果」即可查看帳號進度。";
        }
        catch (Exception exception)
        {
            DashboardStatusText.Text = $"無法觸發 workflow：{exception.Message}";
        }
        finally
        {
            TriggerClaimButton.IsEnabled = true;
            RefreshDashboardButton.IsEnabled = true;
        }
    }

    private async Task RefreshScheduleAsync()
    {
        if (_readingSchedule || _lifetimeCancellation.IsCancellationRequested) return;
        _readingSchedule = true;
        try
        {
            var schedule = await _githubActions.GetScheduleAsync();
            ScheduleStateText.Text = schedule.Paused ? "自動簽到已暫停" : "自動簽到已啟用";
            ScheduleIndicator.Fill = Avalonia.Media.Brush.Parse(schedule.Paused ? "#C17608" : "#176C59");
            ScheduleReasonText.Text = schedule.Paused
                ? "已登入的帳號都沒有每日簽到入口。下月 1 日會再試，期間仍可手動執行。"
                : "依每日排程執行。GitHub Actions 排隊時，實際開始時間可能延後。";
            NextTriggerText.Text = schedule.NextTrigger.ToString("yyyy/MM/dd  HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            ScheduleIndicator.Fill = Avalonia.Media.Brushes.Gray;
            ScheduleStateText.Text = "無法確認自動簽到排程";
            ScheduleReasonText.Text = "請檢查網路及 GitHub CLI 登入狀態，再按「更新執行結果」。";
            NextTriggerText.Text = "尚未確認";
        }
        finally { _readingSchedule = false; }
    }

    private void ShowSelectedPage()
    {
        DashboardView.IsVisible = Navigation.SelectedIndex == 0;
        if (DashboardView.IsVisible) _ = RefreshScheduleAsync();
        AccountView.IsVisible = Navigation.SelectedIndex == 1;
        LoginView.IsVisible = Navigation.SelectedIndex == 2;
        PageScroll.Offset = default;
    }

    private void UpdateLayoutForWidth(double width)
    {
        var narrow = width < 620;
        Grid.SetColumn(Navigation, narrow ? 0 : 1);
        Grid.SetRow(Navigation, narrow ? 1 : 0);
        Navigation.HorizontalAlignment = narrow ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;
        Header.RowSpacing = narrow ? 6 : 0;
        Header.Margin = narrow ? new Thickness(12, 8) : new Thickness(24, 10);
        PageBody.Margin = narrow ? new Thickness(12, 14) : new Thickness(28, 22, 28, 26);
        var singleColumn = width < 790;
        CircuitArt.IsVisible = !singleColumn;
        Grid.SetColumn(NextTriggerPanel, singleColumn ? 0 : 1);
        Grid.SetRow(NextTriggerPanel, singleColumn ? 1 : 0);
        ScheduleSummary.RowSpacing = singleColumn ? 12 : 0;
        ScheduleSummary.ColumnSpacing = singleColumn ? 0 : 20;
        // Collapse the schedule track as its panel moves below the results.
        DashboardColumns.ColumnDefinitions[1].Width = new GridLength(singleColumn ? 0 : 270);
        DashboardColumns.ColumnSpacing = singleColumn ? 0 : 16;
        DashboardColumns.RowSpacing = singleColumn ? 16 : 0;
        Grid.SetColumn(SchedulePanel, singleColumn ? 0 : 1);
        Grid.SetRow(SchedulePanel, singleColumn ? 1 : 0);
    }

    private async void RefreshDashboardButton_OnClick(object? sender, RoutedEventArgs e)
    {
        TriggerClaimButton.IsEnabled = false;
        RefreshDashboardButton.IsEnabled = false;
        DashboardStatusText.Text = "正在讀取 GitHub Actions 執行紀錄…";
        try
        {
            _ = RefreshScheduleAsync();
            var pointsPerClaim = ParsePointsPerClaim();
            var snapshot = await _githubActions.GetSnapshotAsync(pointsPerClaim);
            RenderDashboard(snapshot);
        }
        catch (Exception exception)
        {
            DashboardStatusText.Text = $"無法讀取 GitHub Actions：{exception.Message}";
        }
        finally
        {
            TriggerClaimButton.IsEnabled = true;
            RefreshDashboardButton.IsEnabled = true;
        }
    }

    private decimal ParsePointsPerClaim()
    {
        if (decimal.TryParse(PointsPerClaimTextBox.Text, out var points) && points >= 0) return points;
        PointsPerClaimTextBox.Text = "20";
        return 20;
    }

    private void RenderDashboard(DashboardSnapshot snapshot)
    {
        SuccessfulAccountsMetric.Text = $"{snapshot.SuccessfulAccounts.Length} 個";
        ConsecutiveSuccessActionDaysMetric.Text = $"{snapshot.ConsecutiveSuccessActionDays} 天";
        MonthlyPointsMetric.Text = snapshot.MonthlyClaimedPoints.ToString("0.##");
        LastSuccessfulActionMetric.Text = FormatActionTime(snapshot.LastSuccessfulActionTime);
        LastFailedActionMetric.Text = FormatActionTime(snapshot.LastFailedActionTime);
        ResultsHeader.IsVisible = snapshot.Accounts.Length > 0;

        if (snapshot.LatestRun is null)
        {
            DashboardStatusText.Text = "找不到每日簽到 workflow 的執行紀錄。";
            ActionAccountResultsPanel.Children.Clear();
            return;
        }

        var runStatus = string.IsNullOrWhiteSpace(snapshot.LatestRun.Conclusion)
            ? snapshot.LatestRun.Status
            : snapshot.LatestRun.Conclusion;
        var unconfiguredCount = snapshot.Accounts.Count(account => !account.IsConfigured);
        DashboardStatusText.Text =
            $"最近執行 {snapshot.LatestRun.CreatedAt.LocalDateTime:g}（{runStatus}）。" +
            $"成功 {snapshot.SuccessfulAccounts.Length} 個、失敗 {snapshot.FailedAccounts.Length} 個、未設定 {unconfiguredCount} 個。";

        ActionAccountResultsPanel.Children.Clear();
        foreach (var account in snapshot.Accounts)
        {
            var alias = account.IsConfigured
                ? _accountAliases.GetValueOrDefault(account.Number) ?? account.Alias
                : "未設定帳號";
            var result = !account.IsConfigured
                ? "尚未設定登入狀態"
                : account.IsSuccessful
                ? "登入有效、領取流程成功"
                : account.IsCompleted ? "登入或領取流程失敗" : "尚在執行或未設定";
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("58,*,*"), ColumnSpacing = 8, Margin = new Thickness(0, 6) };
            row.Children.Add(new TextBlock { Text = $"帳號 {account.Number:00}", FontWeight = Avalonia.Media.FontWeight.SemiBold });
            var aliasText = new TextBlock { Text = alias, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(aliasText, alias);
            Grid.SetColumn(aliasText, 1);
            row.Children.Add(aliasText);
            var stateText = new TextBlock { Text = result };
            stateText.Classes.Add("result");
            if (account.IsConfigured && account.IsCompleted)
                stateText.Classes.Add(account.IsSuccessful ? "success" : "failure");
            Grid.SetColumn(stateText, 2);
            row.Children.Add(stateText);
            ActionAccountResultsPanel.Children.Add(row);
        }

        if (snapshot.Accounts.Length == 0)
            ActionAccountResultsPanel.Children.Add(new TextBlock { Text = "最新 run 尚未建立帳號 job；請稍後再更新。" });
    }

    private static string FormatActionTime(DateTimeOffset? actionTime) =>
        actionTime is { } value ? value.ToString("yyyy/MM/dd HH:mm") : "—";

    private async void CopyStateButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var stateFile = ExistingStateFile();
        if (stateFile is null)
        {
            StatusText.Text = $"找不到 {Path.GetFileName(StateFile)}。請重新執行登入流程。";
            CopyStateButton.IsEnabled = false;
            return;
        }

        var encoded = Convert.ToBase64String(await File.ReadAllBytesAsync(stateFile));
        var duplicateAccounts = await FindDuplicateStateFilesAsync(encoded);
        if (duplicateAccounts.Count > 0)
        {
            ResultText.Text = $"偵測到與帳號 {string.Join("、", duplicateAccounts.Select(number => number.ToString("00")))} 相同的登入狀態，未複製到剪貼簿。";
            StatusText.Text = "請使用不同的 MiniMax 帳號重新登入後再建立狀態，避免重複簽到。";
            return;
        }
        if (Clipboard is { } clipboard) await clipboard.SetTextAsync(encoded);
        ResultText.Text = $"已複製 {Path.GetFileName(stateFile)} 的 Base64（{encoded.Length:N0} 個字元）。貼到 GitHub Repository Secret：{SecretName}。";
        StatusText.Text = "登入狀態已複製；請勿將其貼入聊天訊息或提交到 Git。";
        CopySecretNameButton.IsEnabled = true;
    }

    private async Task<bool> PublishCurrentStateToActionsAsync()
    {
        var stateFile = ExistingStateFile();
        if (stateFile is null)
        {
            SetStatus($"找不到 {Path.GetFileName(StateFile)}。請重新執行登入流程。");
            PublishActionsButton.IsEnabled = false;
            return false;
        }

        var accountNumber = AccountNumber;
        var accountName = AccountAlias ?? $"account-{accountNumber}";
        PublishActionsButton.IsEnabled = false;
        try
        {
            var encoded = Convert.ToBase64String(await File.ReadAllBytesAsync(stateFile));
            var duplicateAccounts = await FindDuplicateStateFilesAsync(encoded);
            if (duplicateAccounts.Count > 0)
            {
                ResultText.Text = $"偵測到與帳號 {string.Join("、", duplicateAccounts.Select(number => number.ToString("00")))} 相同的登入狀態，未同步到 GitHub。";
                SetStatus("請使用不同的 MiniMax 帳號重新登入後再建立狀態，避免重複簽到。");
                return false;
            }

            SetStatus($"正在安全寫入 GitHub Actions Secret：{SecretName}…");
            await _githubActions.PublishLoginStateAsync(accountNumber, encoded, accountName);
            if (_lifetimeCancellation.IsCancellationRequested || AccountNumber != accountNumber) return false;

            ResultText.Text = $"已更新 {SecretName} 和 {AccountNameVariable}。";
            return true;
        }
        catch (Exception exception)
        {
            ResultText.Text = "登入狀態仍保留在這台電腦，尚未同步到 GitHub。可完成 GitHub CLI 登入後重試。";
            SetStatus($"GitHub Actions 同步失敗：{exception.Message}");
            return false;
        }
    }

    private void BuildAliasList()
    {
        AliasListPanel.Children.Clear();
        foreach (var number in DesktopAccounts.Numbers)
        {
            var input = new TextBox
            {
                PlaceholderText = "帳號名稱（可留白）",
                Text = _accountAliases.GetValueOrDefault(number) ?? string.Empty,
            };
            var accountNumber = number;
            AutomationProperties.SetName(input, $"帳號 {number:00} 別名");
            input.TextChanged += (_, _) =>
            {
                var alias = input.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(alias)) _accountAliases.Remove(accountNumber);
                else _accountAliases[accountNumber] = alias;
                if (accountNumber == AccountNumber) UpdateSecretName();
            };
            _aliasInputs[number] = input;

            var copyInput = new TextBox
            {
                PlaceholderText = "自訂複製內容（選填）",
                Text = _copyOverrides.GetValueOrDefault(number) ?? string.Empty,
            };
            AutomationProperties.SetName(copyInput, $"帳號 {number:00} 複製內容");
            copyInput.TextChanged += (_, _) =>
            {
                var value = copyInput.Text?.Trim() ?? string.Empty;
                if (value.Length == 0) _copyOverrides.Remove(accountNumber);
                else _copyOverrides[accountNumber] = value;
                if (accountNumber == AccountNumber) UpdateSecretName();
            };
            _copyInputs[number] = copyInput;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("78,*,*"), ColumnSpacing = 6 };
            row.Children.Add(new TextBlock { Text = $"帳號 {number:00}", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            Grid.SetColumn(input, 1);
            row.Children.Add(input);
            Grid.SetColumn(copyInput, 2);
            row.Children.Add(copyInput);
            AliasListPanel.Children.Add(row);
        }
    }

    private async void SaveAliasesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        foreach (var (number, input) in _aliasInputs)
        {
            var alias = input.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(alias)) _accountAliases.Remove(number);
            else _accountAliases[number] = alias;
        }

        foreach (var (number, input) in _copyInputs)
        {
            var value = input.Text?.Trim() ?? string.Empty;
            if (value.Length == 0) _copyOverrides.Remove(number);
            else _copyOverrides[number] = value;
        }
        var directory = Path.GetDirectoryName(AliasFile);
        if (directory is not null) Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(CopyFile, JsonSerializer.Serialize(_copyOverrides));
        await File.WriteAllTextAsync(AliasFile, JsonSerializer.Serialize(_accountAliases));
        UpdateSecretName();
        AliasStatusText.Text = "帳號別名已儲存在這台電腦。";
    }

    private string? ExistingStateFile()
    {
        if (File.Exists(StateFile)) return StateFile;
        return File.Exists(LegacyStateFile) ? LegacyStateFile : null;
    }

    private async Task<IReadOnlyList<int>> FindDuplicateStateFilesAsync(string currentState)
    {
        var duplicates = new List<int>();
        foreach (var file in Directory.EnumerateFiles(_workspace, "auth-*.json"))
        {
            if (string.Equals(file, StateFile, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(file, LegacyStateFile, StringComparison.OrdinalIgnoreCase))
                continue;

            var suffix = Path.GetFileNameWithoutExtension(file)["auth-".Length..];
            if (!int.TryParse(suffix, out var accountNumber)) continue;
            if (Convert.ToBase64String(await File.ReadAllBytesAsync(file)) == currentState)
                duplicates.Add(accountNumber);
        }
        return duplicates;
    }

    private static string AliasFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MiniMaxFlow",
        "account-aliases.json");

    private static Dictionary<int, string> LoadAccountAliases()
    {
        var defaults = new Dictionary<int, string>
        {
            [1] = "huang1988pioneer",
            [2] = "abuhg17",
            [3] = "goldshoot0720",
            [4] = "chbondg2",
            [5] = "feng33feng35feng3",
            [6] = "fengtuprinfo",
        };
        return LoadNames(AliasFile, defaults);
    }

    private static string CopyFile => Path.ChangeExtension(AliasFile, "copy.json");

    private static Dictionary<int, string> LoadNames(string path, Dictionary<int, string> defaults)
    {
        if (!File.Exists(path)) return defaults;

        try
        {
            return JsonSerializer.Deserialize<Dictionary<int, string>>(File.ReadAllText(path)) ?? defaults;
        }
        catch (JsonException)
        {
            return defaults;
        }
    }

    private static readonly string? BundledLogin = OperatingSystem.IsMacOS() &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "node"))
        ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../Resources/login"))
        : null;

    private async Task EnsurePlaywrightAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(Path.Combine(BundledLogin ?? _workspace, "node_modules", "playwright", "cli.js")))
        {
            SetStatus("已找到 Playwright 相依套件。");
            return;
        }

        if (BundledLogin is not null)
            throw new InvalidOperationException("應用程式缺少 Playwright，請重新安裝 MiniMaxFlow。");

        var maximumWait = TimeSpan.FromMinutes(3);
        SetStatus("第一次使用，正在安裝登入工具所需元件…");
        try
        {
            await RunProcessAsync(
                NodeCommandPath("npm"),
                ["install"],
                _workspace,
                timeout: maximumWait,
                waitingUpdate: elapsed => SetStatus($"第一次使用，正在安裝登入工具所需元件（已等待 {FormatElapsed(elapsed)}／最多 {FormatElapsed(maximumWait)}）…"),
                cancellationToken: cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new InvalidOperationException(
                "安裝 Playwright 相依套件超過 3 分鐘，已自動停止。請確認網路正常後重試。",
                exception);
        }
    }

    private async Task<LoginBrowser> ChooseLoginBrowserAsync(CancellationToken cancellationToken)
    {
        var installedBrowser = FindInstalledBrowser();
        if (installedBrowser is not null)
        {
            SetStatus($"已找到 {installedBrowser.DisplayName}，將直接使用，不需下載 Chromium。");
            return installedBrowser;
        }

        var maximumWait = TimeSpan.FromMinutes(5);
        SetStatus("找不到可用的 Microsoft Edge 或 Google Chrome，正在準備 Playwright Chromium…");
        try
        {
            await RunProcessAsync(
                NodeCommandPath("node"),
                [Path.Combine(BundledLogin ?? _workspace, "node_modules", "playwright", "cli.js"), "install", "chromium"],
                _workspace,
                timeout: maximumWait,
                waitingUpdate: elapsed => SetStatus($"正在準備 Playwright Chromium（已等待 {FormatElapsed(elapsed)}／最多 {FormatElapsed(maximumWait)}）…"),
                cancellationToken: cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new InvalidOperationException(
                "內建 Chromium 準備超過 5 分鐘，已自動停止。請安裝或更新 Microsoft Edge／Google Chrome 後重試。",
                exception);
        }

        return new LoginBrowser(null, "Playwright Chromium", Array.Empty<string>());
    }

    private static LoginBrowser? FindInstalledBrowser() =>
        GetInstalledBrowserCandidates().FirstOrDefault(candidate => candidate.ExecutablePaths.Any(File.Exists));

    private static IReadOnlyList<LoginBrowser> GetInstalledBrowserCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            var programFiles = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            }.Where(path => !string.IsNullOrWhiteSpace(path));
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            return new[]
            {
                new LoginBrowser(
                    "msedge",
                    "Microsoft Edge",
                    programFiles
                        .Select(path => Path.Combine(path, "Microsoft", "Edge", "Application", "msedge.exe"))
                        .Append(Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"))
                        .ToArray()),
                new LoginBrowser(
                    "chrome",
                    "Google Chrome",
                    programFiles
                        .Select(path => Path.Combine(path, "Google", "Chrome", "Application", "chrome.exe"))
                        .Append(Path.Combine(localAppData, "Google", "Chrome", "Application", "chrome.exe"))
                        .ToArray()),
            };
        }

        if (OperatingSystem.IsMacOS())
        {
            return new[]
            {
                new LoginBrowser("msedge", "Microsoft Edge", ["/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"]),
                new LoginBrowser("chrome", "Google Chrome", ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"]),
            };
        }

        return new[]
        {
            new LoginBrowser("msedge", "Microsoft Edge", ["/usr/bin/microsoft-edge", "/usr/bin/microsoft-edge-stable"]),
            new LoginBrowser("chrome", "Google Chrome", ["/usr/bin/google-chrome", "/usr/bin/google-chrome-stable"]),
        };
    }

    private void SetStatus(string status)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            StatusText.Text = status;
            return;
        }

        Dispatcher.UIThread.Post(() => StatusText.Text = status);
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalMinutes >= 1
            ? $"{Math.Ceiling(elapsed.TotalMinutes):0} 分鐘"
            : $"{Math.Max(1, Math.Ceiling(elapsed.TotalSeconds)):0} 秒";

    private static async Task RunProcessAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan? timeout = null,
        Action<TimeSpan>? waitingUpdate = null,
        Action<string>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        // npm uses /usr/bin/env node even when started by absolute path.
        if (OperatingSystem.IsMacOS())
            process.StartInfo.Environment["PATH"] = $"{Path.GetDirectoryName(fileName)}:{process.StartInfo.Environment["PATH"]}:/opt/homebrew/bin:/usr/local/bin";
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        cancellationToken.ThrowIfCancellationRequested();
        if (!process.Start()) throw new InvalidOperationException($"無法啟動 {fileName}。");
        var standardOutput = ReadOutputLinesAsync(process.StandardOutput, onOutputLine);
        var standardError = process.StandardError.ReadToEndAsync();
        var processExit = process.WaitForExitAsync();
        var elapsed = Stopwatch.StartNew();
        try
        {
            while (!processExit.IsCompleted)
            {
                var nextUpdate = TimeSpan.FromSeconds(5);
                if (timeout is { } maximumWait)
                {
                    var remaining = maximumWait - elapsed.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                        throw new TimeoutException($"{fileName} 超過 {FormatElapsed(maximumWait)} 尚未完成。");
                    if (remaining < nextUpdate) nextUpdate = remaining;
                }

                if (await Task.WhenAny(processExit, Task.Delay(nextUpdate, cancellationToken)) == processExit)
                    break;

                cancellationToken.ThrowIfCancellationRequested();
                if (timeout is { } timeoutAfter && elapsed.Elapsed >= timeoutAfter)
                    throw new TimeoutException($"{fileName} 超過 {FormatElapsed(timeoutAfter)} 尚未完成。");
                waitingUpdate?.Invoke(elapsed.Elapsed);
            }

            await processExit;
        }
        catch (OperationCanceledException)
        {
            await StopProcessTreeAsync(process);
            throw;
        }
        catch (TimeoutException)
        {
            await StopProcessTreeAsync(process);
            throw;
        }

        var output = await standardOutput;
        var error = await standardError;
        if (process.ExitCode != 0)
        {
            var details = SummarizeProcessFailure(error, output);
            throw new InvalidOperationException(
                $"{fileName} 執行失敗（結束碼 {process.ExitCode}）。{details}");
        }
    }

    private static async Task<string> ReadOutputLinesAsync(StreamReader reader, Action<string>? onLine)
    {
        var output = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line is null) return output.ToString();
            output.AppendLine(line);
            onLine?.Invoke(line);
        }
    }

    private static async Task StopProcessTreeAsync(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited between the status check and Kill.
        }

        try
        {
            await process.WaitForExitAsync();
        }
        catch (InvalidOperationException)
        {
            // There is nothing left to wait for.
        }
    }

    private sealed record LoginBrowser(string? Channel, string DisplayName, IReadOnlyList<string> ExecutablePaths);

    private static string SummarizeProcessFailure(string standardError, string standardOutput)
    {
        var details = string.IsNullOrWhiteSpace(standardError) ? standardOutput : standardError;
        var lines = details
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(12);
        var summary = string.Join(Environment.NewLine, lines);
        if (summary.Length > 1_500) summary = summary[..1_500] + "…";
        return string.IsNullOrWhiteSpace(summary) ? string.Empty : $"{Environment.NewLine}{summary}";
    }

    private static string NodeCommandPath(string commandName)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (BundledLogin is not null && commandName == "node")
                return Path.Combine(AppContext.BaseDirectory, "node");

            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
                         .Concat(["/opt/homebrew/bin", "/usr/local/bin"]))
            {
                var path = Path.Combine(directory, commandName);
                if (Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
            }
            throw new InvalidOperationException($"找不到 {commandName}，請安裝 Node.js 或使用內含登入工具的 MiniMaxFlow.app。");
        }
        if (!OperatingSystem.IsWindows()) return commandName;

        var nodeDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "nodejs");
        var executableName = commandName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            ? commandName
            : $"{commandName}.cmd";
        var commandPath = Path.Combine(nodeDirectory, executableName);
        return File.Exists(commandPath) ? commandPath : commandName;
    }

    private static string FindWorkspace()
    {
        foreach (var startPath in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory }.Distinct())
        {
            for (var directory = new DirectoryInfo(startPath); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "package.json")) &&
                    File.Exists(Path.Combine(directory.FullName, "scripts", "capture-login.mjs")) &&
                    IsWritableDirectory(directory.FullName))
                    return directory.FullName;
        }

        var workspace = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MiniMaxFlow",
            "workspace");
        Directory.CreateDirectory(workspace);
        if (BundledLogin is null) EnsureNodeProjectFiles(workspace);
        return workspace;
    }

    private static bool IsWritableDirectory(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".minimax-flow-write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception) when (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            return false;
        }
    }

    private static void EnsureNodeProjectFiles(string workspace)
    {
        // Playwright is installed here, so the packaged ES module must also live here for Node to resolve it.
        var scripts = Directory.CreateDirectory(Path.Combine(workspace, "scripts"));
        var capturePath = Path.Combine(scripts.FullName, "capture-login.mjs");
        using var resource = typeof(MainWindow).Assembly.GetManifestResourceStream("MiniMaxFlow.capture-login.mjs")
            ?? throw new InvalidOperationException("應用程式缺少登入腳本。");
        using var reader = new StreamReader(resource);
        var captureScript = reader.ReadToEnd();
        if (!File.Exists(capturePath) || File.ReadAllText(capturePath) != captureScript)
        {
            var temporaryPath = Path.Combine(scripts.FullName, Path.GetRandomFileName());
            try
            {
                File.WriteAllText(temporaryPath, captureScript);
                File.Move(temporaryPath, capturePath, overwrite: true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        var packageJson = Path.Combine(workspace, "package.json");
        if (!File.Exists(packageJson))
        {
            File.WriteAllText(packageJson, """
            {
              "name": "minimax-flow-login-workspace",
              "private": true,
              "version": "1.0.0",
              "type": "module",
              "devDependencies": {
                "playwright": "1.55.0"
              }
            }
            """);
        }
    }
}
