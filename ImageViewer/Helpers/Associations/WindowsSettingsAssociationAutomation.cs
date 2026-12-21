using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace ImageViewer.Helpers.Associations;

/// <summary>Windows の既定のアプリ画面を、ユーザーが選んだ形式だけ操作します。</summary>
public static class WindowsSettingsAssociationAutomation
{
    private static readonly string[] SetDefaultButtonNames = { "既定値を設定する", "既定に設定", "Set default" };
    private const string AssociationsListId = "SystemSettings_DefaultApps_DefaultApplicationAssociations_ListView";
    private const string AssociationItemIdPrefix = "SystemSettings_DefaultApps_App_User_Image Viewer";
    private const string PickerHeaderId = "HeaderTextBlock";
    private const string PickerAppListId = "OpenWith_GroupedAppList";
    private const string PickerConfirmationId = "OpenWith_SingleButton";
    private sealed record PickerContext(AutomationElement Window, AutomationElement Content, IntPtr ContentHandle);

#if DEBUG
    /// <summary>候補選択や確定をせず、一つの形式の選択画面を開いて診断します。</summary>
    public static void Preview(string extension, string reportPath)
    {
        if (!DirectoryImageCatalog.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("対応していない拡張子です。", nameof(extension));
        Task.Run(() =>
        {
            var trace = new StringBuilder("Preview top-level window observations").AppendLine();
            try
            {
                DefaultAppsSettings.Open();
                AutomationElement window = WaitForSettingsWindow();
                trace.AppendLine(ActivateSettingsWindow(window));
                AutomationElement row = GetVisibleExtensionRow(window, extension.ToLowerInvariant());
                if (row.Current.IsKeyboardFocusable) row.SetFocus();
                trace.Append("BEFORE INVOKE NativeWindowHandle=0x").Append(window.Current.NativeWindowHandle.ToString("X", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(" Foreground=0x").Append(GetForegroundWindow().ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(" RowHasKeyboardFocus=").Append(row.Current.HasKeyboardFocus).AppendLine();
                Invoke(row);
                var timer = Stopwatch.StartNew();
                bool observedPicker = false;
                double nextObservationSeconds = 0;
                while (timer.Elapsed < TimeSpan.FromSeconds(8))
                {
                    EnsureWindowAvailable(window);
                    if (timer.Elapsed.TotalSeconds >= nextObservationSeconds)
                    {
                        trace.Append("T+").Append(timer.Elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)).AppendLine("s");
                        AppendTopLevelMetadata(trace);
                        nextObservationSeconds += 0.75;
                    }
                    var pickers = FindPickerWindows().Where(picker => !picker.Current.IsOffscreen).ToArray();
                    if (pickers.Length > 1)
                        throw new InvalidOperationException("アプリ選択画面が複数開いているため、対象を確認できませんでした。");
                    if (pickers.Length == 1)
                    {
                        PickerContext? picker = FindPickerContent(pickers[0]);
                        if (picker is not null)
                        {
                            EnsurePickerForExtension(picker, extension.ToLowerInvariant());
                            observedPicker = true;
                            break;
                        }
                    }
                    Thread.Sleep(150);
                }
                if (!observedPicker)
                    throw new InvalidOperationException("既定のアプリを選ぶ画面が開いたことを確認できませんでした。");
            }
            finally
            {
                // この診断経路はアプリの選択と変更の確定を呼び出しません。
                Inspect(reportPath);
                File.AppendAllText(reportPath, Environment.NewLine + trace, new UTF8Encoding(true));
            }
        }).GetAwaiter().GetResult();
    }
#endif

    /// <summary>Windows の選択画面で、明示的に要求された形式の既定アプリを変更します。</summary>
    /// <remarks>
    /// 選択画面の候補は、インストーラーが登録した表示名（インストール時の言語で「アニメーション画像ビューアー」か「Animated Image Viewer」）で探します。
    /// </remarks>
    internal static IReadOnlyList<AssociationResult> Apply(IReadOnlyList<string> extensions)
        => ApplyCore(extensions, DefaultImageAssociations.RegisteredDisplayName(), DefaultImageAssociations.ProgId);

#if DEBUG
    /// <summary>同じ操作を既存の既定アプリに戻す検証にも利用します。CLI から任意アプリは指定できません。</summary>
    internal static IReadOnlyList<AssociationResult> Apply(IReadOnlyList<string> extensions, string targetAppName, string targetProgId)
        => ApplyCore(extensions, targetAppName, targetProgId);
#endif

    private static IReadOnlyList<AssociationResult> ApplyCore(IReadOnlyList<string> extensions, string targetAppName, string targetProgId)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetAppName);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetProgId);
        if (extensions.Any(extension => !DirectoryImageCatalog.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("対応していない拡張子です。", nameof(extensions));
        string[] selected = extensions.Select(extension => extension.ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // 自分自身の WPF ウィンドウを表示する前に、独立した MTA スレッドで UIA を利用します。
        return Task.Run(() => ApplyOnAutomationThread(selected, targetAppName, targetProgId)).GetAwaiter().GetResult();
    }

    private static IReadOnlyList<AssociationResult> ApplyOnAutomationThread(IReadOnlyList<string> extensions, string targetAppName, string targetProgId)
    {
        var results = new List<AssociationResult>();
        if (extensions.Count == 0) return results;
        PickerContext? activePicker = null;
        string? activeExtension = null;
        try
        {
            if (FindPickerWindows().Any(picker => !picker.Current.IsOffscreen))
                throw new InvalidOperationException("別のアプリ選択画面が開いています。閉じてから再実行してください。");
            DefaultAppsSettings.Open();
            AutomationElement window = WaitForSettingsWindow();
            ActivateSettingsWindow(window);
            var batchTimer = Stopwatch.StartNew();
            foreach (string extension in extensions)
            {
                if (batchTimer.Elapsed > TimeSpan.FromMinutes(5))
                    throw new InvalidOperationException("Windows 設定の操作が制限時間を超えたため、中止しました。");
                if (string.Equals(DefaultImageAssociations.QueryEffectiveDefault(extension), targetProgId,
                    StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new AssociationResult(extension, true, $"既に {targetAppName} が既定のアプリです。"));
                    continue;
                }

                EnsureWindowAvailable(window);
                EnsureApplicationPage(window);
                ActivateSettingsWindow(window);
                if (FindPickerWindows().Any(picker => !picker.Current.IsOffscreen))
                    throw new InvalidOperationException("想定外のアプリ選択画面が開いているため、中止しました。");
                AutomationElement row = GetVisibleExtensionRow(window, extension);
                if (row.Current.IsKeyboardFocusable) row.SetFocus();
                Invoke(row);
                PickerContext picker = WaitForPicker(window, extension);
                activePicker = picker;
                activeExtension = extension;
                AutomationElement app = WaitFor(() =>
                {
                    EnsurePickerForExtension(picker, extension);
                    return FindExactAppChoice(picker, targetAppName);
                }, window, TimeSpan.FromSeconds(10), $"{targetAppName} の選択候補を確認できませんでした。");
                BringIntoView(app);
                EnsureWindowAvailable(window);
                EnsurePickerForExtension(picker, extension);
                if (!app.Current.IsEnabled || app.Current.IsOffscreen
                    || !app.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selection))
                    throw new InvalidOperationException($"{targetAppName} の選択方法を確認できなかったため、中止しました。");
                ((SelectionItemPattern)selection).Select();
                WaitForSelectedApp(window, picker, extension, targetAppName);
                WaitForConfirmationAndVerify(window, picker, extension, targetAppName, targetProgId);
                results.Add(new AssociationResult(extension, true, $"Windows の設定画面で {targetAppName} に変更しました。"));
                WaitForPickerDismissal(picker.Window);
                activePicker = null;
                activeExtension = null;
            }
        }
        catch (Exception exception)
        {
            // 閉じられた画面や想定外の状態を操作し続けず、残りの形式は変更しません。
            string cleanup = activePicker is not null && activeExtension is not null
                ? TryCloseOwnedPicker(activePicker, activeExtension) : string.Empty;
            foreach (string extension in extensions.Skip(results.Count))
                results.Add(new AssociationResult(extension, false, $"Windows 設定の自動操作を中止しました: {exception.Message} {cleanup}".TrimEnd()));
            if (results.Count == extensions.Count && results.All(result => result.Success))
            {
                // 既定アプリの変更自体が確認済みなら、その結果を保ちつつ画面終了の問題を明記します。
                AssociationResult last = results[^1];
                results[^1] = last with { Message = $"{last.Message} 設定画面の終了を確認できませんでした。{cleanup}" };
            }
        }
        return results;
    }

    private static string TryCloseOwnedPicker(PickerContext picker, string extension)
    {
        try
        {
            if (picker.Window.Current.IsOffscreen) return string.Empty;
            // 自分の操作で取得した同じ形式・同じ内容の選択画面だけを取り消します。
            EnsurePickerForExtension(picker, extension);
            if (!picker.Window.TryGetCurrentPattern(WindowPattern.Pattern, out object? window))
                return "開いているアプリ選択画面を手動で閉じてください。";
            ((WindowPattern)window).Close();
            WaitForPickerDismissal(picker.Window);
            return "アプリ選択画面を閉じました。";
        }
        catch (ElementNotAvailableException) { return string.Empty; }
        catch (Exception exception)
        {
            Debug.WriteLine(exception);
            return "アプリ選択画面が閉じたことを確認できませんでした。開いていれば手動で閉じてください。";
        }
    }

    private static AutomationElement WaitForSettingsWindow()
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            var candidates = FindSettingsWindows().Where(window => !window.Current.IsOffscreen).ToArray();
            if (candidates.Length > 1)
                throw new InvalidOperationException("Windows 設定の対象ウィンドウを一意に確認できませんでした。");
            if (candidates.Length == 1)
            {
                try
                {
                    EnsureApplicationPage(candidates[0]);
                    return candidates[0];
                }
                catch (InvalidOperationException) { }
            }
            Thread.Sleep(150);
        }
        throw new InvalidOperationException("Image Viewer の既定のアプリ設定画面を確認できませんでした。");
    }

    private static void EnsureApplicationPage(AutomationElement window)
    {
        AutomationElement? list = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, AssociationsListId));
        bool hasRegisteredApp = list?.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)).Cast<AutomationElement>()
            .Any(element => element.Current.AutomationId.StartsWith(AssociationItemIdPrefix + ".", StringComparison.Ordinal)) == true;
        if (!hasRegisteredApp)
            throw new InvalidOperationException("Image Viewer の設定画面から移動したため、中止しました。");
    }

    private static AutomationElement? FindExtensionRowButton(AutomationElement window, string extension)
    {
        EnsureApplicationPage(window);
        AutomationElement list = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, AssociationsListId));
        var groupCondition = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, AssociationItemIdPrefix + extension + "DefaultAssociation_ButtonEntityItem"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, AssociationItemIdPrefix + extension + "ChooseDefault_ButtonEntityItem"));
        var groups = list.FindAll(TreeScope.Descendants, groupCondition).Cast<AutomationElement>().ToArray();
        if (groups.Length > 1)
            throw new InvalidOperationException($"{extension} の選択行が複数あり、対象を確認できませんでした。");
        if (groups.Length == 0) return null;
        var buttons = groups[0].FindAll(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "EntityItemButton")))
            .Cast<AutomationElement>().ToArray();
        if (buttons.Length > 1)
            throw new InvalidOperationException($"{extension} の操作ボタンを一意に確認できませんでした。");
        AutomationElement? button = buttons.SingleOrDefault();
        return button?.Current.IsEnabled == true ? button : null;
    }

    private static AutomationElement? FindExactAppChoice(PickerContext picker, string targetAppName)
    {
        AutomationElement list = GetPickerControl(picker.Content, PickerAppListId, ControlType.List)
            ?? throw new InvalidOperationException("アプリ選択一覧を確認できなかったため、中止しました。");
        var candidates = new List<AutomationElement>();
        var labels = list.FindAll(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty, targetAppName))).Cast<AutomationElement>();
        foreach (AutomationElement label in labels)
        {
            AutomationElement? candidate = label;
            for (int level = 0; level < 5 && candidate is not null && !SameElement(candidate, list); level++)
            {
                if (candidate.Current.ControlType == ControlType.ListItem && candidate.Current.IsEnabled
                    && candidate.Current.ProcessId == picker.Window.Current.ProcessId
                    && candidate.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _))
                {
                    AddUnique(candidates, candidate);
                    break;
                }
                candidate = TreeWalker.ControlViewWalker.GetParent(candidate);
            }
        }
        if (candidates.Count > 1)
            throw new InvalidOperationException($"{targetAppName} の選択候補が複数あり、対象を確認できませんでした。");
        return candidates.SingleOrDefault();
    }

    private static PickerContext WaitForPicker(AutomationElement settingsWindow, string extension)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            EnsureWindowAvailable(settingsWindow);
            var candidates = FindPickerWindows().Where(picker => !picker.Current.IsOffscreen).ToArray();
            if (candidates.Length > 1)
                throw new InvalidOperationException("アプリ選択画面が複数あり、対象を確認できませんでした。");
            if (candidates.Length == 1)
            {
                PickerContext? picker = FindPickerContent(candidates[0]);
                if (picker is not null)
                {
                    EnsurePickerForExtension(picker, extension);
                    return picker;
                }
            }
            Thread.Sleep(150);
        }
        throw new InvalidOperationException($"{extension} のアプリ選択画面を確認できませんでした。");
    }

    private static PickerContext? FindPickerContent(AutomationElement picker)
    {
        if (!IsPickerProcess(picker) || picker.Current.IsOffscreen)
            throw new InvalidOperationException("アプリ選択画面が閉じられたか置き換わったため、中止しました。");
        IntPtr parent = new(picker.Current.NativeWindowHandle);
        _ = GetWindowThreadProcessId(parent, out uint processId);
        if (parent == IntPtr.Zero || processId != (uint)picker.Current.ProcessId || picker.Current.ClassName != "Open With")
            throw new InvalidOperationException("確認済みのアプリ選択ウィンドウではないため、中止しました。");
        var handles = new List<IntPtr>();
        _ = EnumChildWindows(parent, (child, _) =>
        {
            handles.Add(child);
            return handles.Count < 128;
        }, IntPtr.Zero);
        var contexts = new List<PickerContext>();
        foreach (IntPtr child in handles)
        {
            if (!IsChild(parent, child)) continue;
            _ = GetWindowThreadProcessId(child, out uint childProcess);
            var className = new StringBuilder(256);
            _ = GetClassNameW(child, className, className.Capacity);
            if (childProcess != processId || className.ToString() != "InputSiteWindowClass") continue;
            AutomationElement content = AutomationElement.FromHandle(child);
            if (content.Current.ProcessId != (int)processId || content.Current.IsOffscreen
                || new IntPtr(content.Current.NativeWindowHandle) != child) continue;
            AutomationElement? header = GetPickerControl(content, PickerHeaderId, ControlType.Text);
            if (header is null || string.IsNullOrWhiteSpace(header.Current.Name)
                || GetPickerControl(content, PickerAppListId, ControlType.List) is null
                || GetPickerControl(content, PickerConfirmationId, ControlType.Button) is null) continue;
            if (!contexts.Any(context => SameElement(context.Content, content))) contexts.Add(new PickerContext(picker, content, child));
        }
        if (contexts.Count > 1)
            throw new InvalidOperationException("選択画面の内容を一意に確認できなかったため、中止しました。");
        return contexts.SingleOrDefault();
    }

    private static AutomationElement? GetPickerControl(AutomationElement content, string automationId, ControlType controlType)
    {
        AutomationElement[] controls = content.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, automationId)).Cast<AutomationElement>().ToArray();
        if (controls.Length > 1 || controls.Any(control => control.Current.ControlType != controlType
            || control.Current.ProcessId != content.Current.ProcessId))
            throw new InvalidOperationException("アプリ選択画面の項目を一意に確認できなかったため、中止しました。");
        return controls.SingleOrDefault();
    }

    private static void EnsurePickerForExtension(PickerContext picker, string extension)
    {
        PickerContext? current = FindPickerContent(picker.Window);
        if (current is null || current.ContentHandle != picker.ContentHandle || !SameElement(current.Content, picker.Content))
            throw new InvalidOperationException("アプリ選択画面の内容が閉じられたか置き換わったため、中止しました。");
        AutomationElement header = GetPickerControl(current.Content, PickerHeaderId, ControlType.Text)!;
        string[] headerExtensions = Regex.Matches(header.Current.Name, @"(?<![\p{L}\p{N}])\.[a-zA-Z0-9]+(?![\p{L}\p{N}])",
            RegexOptions.CultureInvariant).Cast<Match>().Select(match => match.Value).ToArray();
        if (header.Current.IsOffscreen || headerExtensions.Length != 1
            || !string.Equals(headerExtensions[0], extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"選択画面の対象が {extension} であることを確認できなかったため、中止しました。");
    }

    private static void WaitForPickerDismissal(AutomationElement picker)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(3))
        {
            try
            {
                if (!IsPickerProcess(picker) || picker.Current.IsOffscreen) return;
            }
            catch (ElementNotAvailableException) { return; }
            Thread.Sleep(100);
        }
        throw new InvalidOperationException("変更後もアプリ選択画面が開いているため、残りの操作を中止しました。");
    }

    private static AutomationElement GetVisibleExtensionRow(AutomationElement window, string extension)
    {
        AutomationElement? row = FindExtensionRowButton(window, extension);
        if (row is not null && !row.Current.IsOffscreen && !row.Current.BoundingRectangle.IsEmpty) return row;

        // 生成済みの行は ScrollItemPattern を優先し、未生成の行は下の ScrollViewer 探索へ進みます。
        AutomationElement? ancestor = row;
        for (int level = 0; level < 3 && ancestor is not null; level++)
        {
            if (ancestor.TryGetCurrentPattern(ScrollItemPattern.Pattern, out object? item))
            {
                ((ScrollItemPattern)item).ScrollIntoView();
                AutomationElement? visible = WaitForVisibleRow(window, extension, TimeSpan.FromMilliseconds(500));
                if (visible is not null) return visible;
            }
            ancestor = TreeWalker.ControlViewWalker.GetParent(ancestor);
        }

        // 検証済みの設定ページ内のスクロール領域だけを動かします。座標には依存しません。
        ScrollPattern scrolling = GetAssociationPageScrollPattern(window);
        scrolling.SetScrollPercent(ScrollPattern.NoScroll, 0);
        var timer = Stopwatch.StartNew();
        for (int attempt = 0; attempt < 32 && timer.Elapsed < TimeSpan.FromSeconds(12); attempt++)
        {
            AutomationElement? visible = WaitForVisibleRow(window, extension, TimeSpan.FromMilliseconds(300));
            if (visible is not null) return visible;
            scrolling = GetAssociationPageScrollPattern(window);
            if (scrolling.Current.VerticalScrollPercent >= 100) break;
            scrolling.Scroll(ScrollAmount.NoAmount, ScrollAmount.LargeIncrement);
        }
        throw new InvalidOperationException($"{extension} の選択行を表示できなかったため、中止しました。");
    }

    private static AutomationElement? WaitForVisibleRow(AutomationElement window, string extension, TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            EnsureWindowAvailable(window);
            // スクロール後の参照と IsOffscreen を取り直し、古い要素の状態に依存しません。
            AutomationElement? row = FindExtensionRowButton(window, extension);
            if (row is not null && !row.Current.IsOffscreen && !row.Current.BoundingRectangle.IsEmpty) return row;
            Thread.Sleep(100);
        } while (timer.Elapsed < timeout);
        return null;
    }

    private static ScrollPattern GetAssociationPageScrollPattern(AutomationElement window)
    {
        EnsureWindowAvailable(window);
        EnsureApplicationPage(window);
        AutomationElement content = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "pageContent"));
        foreach (string id in new[] { "ItemsControlScrollViewer", AssociationsListId })
        {
            AutomationElement? scroller = content.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, id));
            if (scroller is not null && scroller.TryGetCurrentPattern(ScrollPattern.Pattern, out object? pattern)
                && ((ScrollPattern)pattern).Current.VerticallyScrollable) return (ScrollPattern)pattern;
        }
        throw new InvalidOperationException("画像形式一覧のスクロール領域を確認できなかったため、中止しました。");
    }

    private static void WaitForSelectedApp(AutomationElement window, PickerContext picker, string extension, string targetAppName)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(3))
        {
            EnsureWindowAvailable(window);
            EnsurePickerForExtension(picker, extension);
            if (IsRequestedAppSelected(picker, targetAppName)) return;
            Thread.Sleep(100);
        }
        throw new InvalidOperationException($"{targetAppName} の選択が反映されなかったため、変更を確定せず中止しました。");
    }

    private static bool IsRequestedAppSelected(PickerContext picker, string targetAppName)
    {
        AutomationElement list = GetPickerControl(picker.Content, PickerAppListId, ControlType.List)
            ?? throw new InvalidOperationException("アプリ選択一覧が消えたため、中止しました。");
        if (!list.TryGetCurrentPattern(SelectionPattern.Pattern, out object? listSelection))
            throw new InvalidOperationException("選択済みアプリを一覧から確認できなかったため、中止しました。");
        AutomationElement[] selected = ((SelectionPattern)listSelection).Current.GetSelection();
        if (selected.Length > 1)
            throw new InvalidOperationException("選択済みアプリが複数あるため、変更を確定せず中止しました。");
        AutomationElement? app = FindExactAppChoice(picker, targetAppName);
        return selected.Length == 1 && app is not null && SameElement(selected[0], app)
            && app.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? item)
            && ((SelectionItemPattern)item).Current.IsSelected
            && SameElement(((SelectionItemPattern)item).Current.SelectionContainer, list);
    }

    private static void WaitForConfirmationAndVerify(AutomationElement window, PickerContext picker, string extension, string targetAppName, string targetProgId)
    {
        var timer = Stopwatch.StartNew();
        bool confirmed = false;
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (string.Equals(DefaultImageAssociations.QueryEffectiveDefault(extension), targetProgId,
                StringComparison.OrdinalIgnoreCase)) return;
            if (!confirmed)
            {
                EnsureWindowAvailable(window);
                EnsurePickerForExtension(picker, extension);
                var confirmation = FindConfirmationButtons(picker.Content);
                if (confirmation.Length > 1)
                    throw new InvalidOperationException("既定のアプリ変更の確認ボタンを一意に確認できませんでした。");
                if (confirmation.Length == 1)
                {
                    EnsurePickerForExtension(picker, extension);
                    if (!IsRequestedAppSelected(picker, targetAppName))
                        throw new InvalidOperationException("要求したアプリの選択が変わったため、変更を確定せず中止しました。");
                    Invoke(confirmation[0]);
                    confirmed = true;
                }
            }
            Thread.Sleep(150);
        }
        throw new InvalidOperationException($"{extension} の既定のアプリが {targetAppName} に変わったことを確認できませんでした。");
    }

    private static AutomationElement WaitFor(Func<AutomationElement?> find, AutomationElement window, TimeSpan timeout, string failure)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < timeout)
        {
            EnsureWindowAvailable(window);
            AutomationElement? element = find();
            if (element is not null) return element;
            Thread.Sleep(150);
        }
        throw new InvalidOperationException(failure);
    }

    private static void EnsureWindowAvailable(AutomationElement window)
    {
        try
        {
            if (!IsSettingsProcess(window) && !IsProcess(window, "ApplicationFrameHost"))
                throw new InvalidOperationException("Windows 設定の対象ウィンドウが変わったため、中止しました。");
            if (window.Current.IsOffscreen)
                throw new InvalidOperationException("Windows 設定が閉じられたか非表示になったため、中止しました。");
        }
        catch (ElementNotAvailableException)
        {
            throw new InvalidOperationException("Windows 設定が閉じられたため、中止しました。");
        }
    }

    private static string ActivateSettingsWindow(AutomationElement window)
    {
        EnsureWindowAvailable(window);
        int nativeHandle = window.Current.NativeWindowHandle;
        if (nativeHandle == 0)
            throw new InvalidOperationException("Windows 設定のウィンドウを確認できなかったため、中止しました。");
        var target = new IntPtr(nativeHandle);
        uint targetThread = GetWindowThreadProcessId(target, out uint targetProcess);
        if (targetThread == 0 || targetProcess != (uint)window.Current.ProcessId)
            throw new InvalidOperationException("Windows 設定のウィンドウが置き換わったため、中止しました。");
        bool activated = GetForegroundWindow() == target || SetForegroundWindow(target);
        FocusWindowIfPossible(window);
        if (WaitForForeground(target, TimeSpan.FromMilliseconds(300)))
            return $"SETTINGS ACTIVATION NativeWindowHandle=0x{target.ToInt64():X}, SetForegroundWindow={activated}, AttachThreadInput=not needed";

        uint currentThread = GetCurrentThreadId();
        if (targetThread == currentThread)
            throw ForegroundFailure(target, activated, "設定画面のスレッドを接続できませんでした。");
        // USER のメッセージキューを作成します。メッセージの削除・送信やキー入力は行いません。
        IntPtr message = Marshal.AllocHGlobal(64);
        try { _ = PeekMessageW(message, IntPtr.Zero, 0, 0, 0); }
        finally { Marshal.FreeHGlobal(message); }
        if (!AttachThreadInput(currentThread, targetThread, true))
        {
            int error = Marshal.GetLastWin32Error();
            throw ForegroundFailure(target, activated, $"設定画面への AttachThreadInput に失敗しました ({error})。");
        }

        bool fallbackActivated = false;
        try
        {
            // 設定画面の HWND だけを前面化し、接続中に別の UI は操作しません。
            EnsureWindowAvailable(window);
            fallbackActivated = SetForegroundWindow(target);
            if (!WaitForForeground(target, TimeSpan.FromSeconds(2)))
                throw ForegroundFailure(target, fallbackActivated, "スレッド接続後も前面化できませんでした。");
        }
        finally
        {
            // 成功・例外のいずれでも、最初に接続した同じスレッドの組を必ず切断します。
            if (!AttachThreadInput(currentThread, targetThread, false))
            {
                int error = Marshal.GetLastWin32Error();
                throw ForegroundFailure(target, fallbackActivated, $"前面化後の AttachThreadInput 切断に失敗しました ({error})。");
            }
        }
        FocusWindowIfPossible(window);
        return $"SETTINGS ACTIVATION NativeWindowHandle=0x{target.ToInt64():X}, SetForegroundWindow={activated}, "
            + $"AttachSettingsThread={targetThread}, AttachThreadInput=True, ForegroundFallback={fallbackActivated}, Detach=True";
    }

    private static void FocusWindowIfPossible(AutomationElement window)
    {
        if (window.Current.IsKeyboardFocusable)
        {
            try { window.SetFocus(); }
            catch (InvalidOperationException) { }
        }
    }

    private static bool WaitForForeground(IntPtr target, TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        while (GetForegroundWindow() != target && timer.Elapsed < timeout) Thread.Sleep(100);
        return GetForegroundWindow() == target;
    }

    private static InvalidOperationException ForegroundFailure(IntPtr target, bool activated, string detail)
    {
#if DEBUG
        Debug.WriteLine($"Settings foreground failure: target=0x{target.ToInt64():X}, foreground=0x{GetForegroundWindow().ToInt64():X}, "
            + $"SetForegroundWindow={activated}, {detail}");
#endif
        return new InvalidOperationException("Windows 設定を操作できる状態にできませんでした。設定画面を前面にしてから再実行してください。");
    }

    private static void BringIntoView(AutomationElement element)
    {
        AutomationElement? ancestor = element;
        for (int level = 0; level < 4 && ancestor is not null; level++)
        {
            if (ancestor.TryGetCurrentPattern(ScrollItemPattern.Pattern, out object? scroll))
            {
                ((ScrollItemPattern)scroll).ScrollIntoView();
                break;
            }
            ancestor = TreeWalker.ControlViewWalker.GetParent(ancestor);
        }
        var timer = Stopwatch.StartNew();
        while (element.Current.IsOffscreen && timer.Elapsed < TimeSpan.FromSeconds(2)) Thread.Sleep(100);
        if (element.Current.IsOffscreen)
            throw new InvalidOperationException("対象の選択行を表示できなかったため、中止しました。");
    }

    private static void Invoke(AutomationElement element)
    {
        if (!element.Current.IsEnabled || element.Current.IsOffscreen
            || !element.TryGetCurrentPattern(InvokePattern.Pattern, out object? invoke))
            throw new InvalidOperationException("対象のボタンを安全に操作できなかったため、中止しました。");
        ((InvokePattern)invoke).Invoke();
    }

    private static bool SameElement(AutomationElement left, AutomationElement right) => left.GetRuntimeId().SequenceEqual(right.GetRuntimeId());

    private static void AddUnique(ICollection<AutomationElement> elements, AutomationElement candidate)
    {
        if (!elements.Any(element => SameElement(element, candidate))) elements.Add(candidate);
    }

    private static AutomationElement[] FindConfirmationButtons(AutomationElement window) => window.FindAll(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.AutomationIdProperty, PickerConfirmationId))).Cast<AutomationElement>()
        .Where(button => button.Current.IsEnabled && !button.Current.IsOffscreen
            && SetDefaultButtonNames.Contains(button.Current.Name, StringComparer.Ordinal)
            && button.TryGetCurrentPattern(InvokePattern.Pattern, out _)).ToArray();

#if DEBUG
    /// <summary>既に開いている設定画面のアクセシビリティ情報だけを保存します。</summary>
    public static void Inspect(string reportPath)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA) InspectOnAutomationThread(reportPath);
        else Task.Run(() => InspectOnAutomationThread(reportPath)).GetAwaiter().GetResult();
    }

    private static void InspectOnAutomationThread(string reportPath)
    {
        var report = new StringBuilder("Windows Settings accessibility diagnostics (read only)").AppendLine();
        AppendTopLevelMetadata(report);
        int count = 0;
        foreach (AutomationElement window in FindSettingsWindows())
        {
            report.AppendLine("WINDOW");
            AutomationElement? content = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "pageContent"));
            if (content is not null) InspectElement(content, 0, report, ref count);
            var extraScopes = new List<AutomationElement>();
            foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, Condition.TrueCondition))
            {
                if (!element.Current.IsOffscreen
                    && (element.Current.AutomationId.Contains("AppPicker", StringComparison.OrdinalIgnoreCase)
                        || element.Current.ClassName.Contains("AppPicker", StringComparison.OrdinalIgnoreCase))
                    && (content is null || !IsWithin(element, content))) AddDiagnosticScope(extraScopes, element);
            }
            foreach (AutomationElement confirmation in FindConfirmationButtons(window))
            {
                AutomationElement scope = confirmation;
                AutomationElement? parent = TreeWalker.ControlViewWalker.GetParent(scope);
                while (parent is not null && !SameElement(parent, window))
                {
                    if (parent.Current.AutomationId == "pageContent" || parent.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "pageContent")) is not null) break;
                    scope = parent;
                    parent = TreeWalker.ControlViewWalker.GetParent(scope);
                }
                if (content is null || !IsWithin(scope, content)) AddDiagnosticScope(extraScopes, scope);
            }
            foreach (AutomationElement scope in extraScopes) InspectElement(scope, 0, report, ref count);
            var structuralScopes = new List<AutomationElement>();
            foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, Condition.TrueCondition))
            {
                var current = element.Current;
                bool isDialogCandidate = current.ControlType == ControlType.Window
                    || current.ClassName.Contains("Popup", StringComparison.OrdinalIgnoreCase)
                    || current.ClassName.Contains("Dialog", StringComparison.OrdinalIgnoreCase)
                    || current.AutomationId.Contains("Popup", StringComparison.OrdinalIgnoreCase)
                    || current.AutomationId.Contains("Dialog", StringComparison.OrdinalIgnoreCase);
                if (!isDialogCandidate || SameElement(element, window)
                    || content is not null && (IsWithin(element, content) || IsWithin(content, element))) continue;
                AddDiagnosticScope(structuralScopes, element);
            }
            foreach (AutomationElement scope in structuralScopes)
            {
                report.AppendLine("SETTINGS OUTSIDE-PAGE DIALOG STRUCTURE (names omitted)");
                InspectElement(scope, 0, report, ref count, includeNames: false);
            }
        }
        foreach (AutomationElement picker in FindPickerWindows())
        {
            report.AppendLine("APP PICKER WINDOW");
            InspectElement(picker, 0, report, ref count);
            report.AppendLine("APP PICKER RAW VIEW");
            InspectElement(picker, 0, report, ref count, rawView: true);
            InspectNativePickerChildren(picker, report, ref count);
        }
        if (count == 0) report.AppendLine("No SystemSettings window is available.");
        File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(true));
    }
#endif

    private static IEnumerable<AutomationElement> FindSettingsWindows()
    {
        AutomationElementCollection windows = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
        foreach (AutomationElement window in windows)
        {
            if (IsSettingsProcess(window))
            {
                yield return window;
                continue;
            }
            if (!IsProcess(window, "ApplicationFrameHost")) continue;
            AutomationElementCollection descendants;
            try { descendants = window.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
            catch (ElementNotAvailableException) { continue; }
            foreach (AutomationElement descendant in descendants)
            {
                if (!IsSettingsProcess(descendant)) continue;
                yield return window;
                break;
            }
        }
    }

    private static IEnumerable<AutomationElement> FindPickerWindows()
    {
        var candidates = new List<AutomationElement>();
        AutomationElementCollection windows = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
        foreach (AutomationElement window in windows)
        {
            if (IsPickerProcess(window)) AddUnique(candidates, window);
        }
        // 実際の OpenWith ウィンドウがデスクトップの Children に現れない環境でも、前景 HWND から取得します。
        IntPtr foreground = GetForegroundWindow();
        _ = GetWindowThreadProcessId(foreground, out uint foregroundProcess);
        try
        {
            if (foreground != IntPtr.Zero && foregroundProcess != 0)
            {
                using Process process = Process.GetProcessById((int)foregroundProcess);
                if (process.ProcessName.Equals("OpenWith", StringComparison.OrdinalIgnoreCase)
                    || process.ProcessName.Equals("AppResolverUX", StringComparison.OrdinalIgnoreCase))
                {
                    AutomationElement picker = AutomationElement.FromHandle(foreground);
                    if (picker.Current.ProcessId == (int)foregroundProcess && IsPickerProcess(picker)) AddUnique(candidates, picker);
                }
            }
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            // 無効な HWND や別プロセスの UI を候補に追加しません。
        }
        return candidates;
    }

    private static bool IsPickerProcess(AutomationElement element) => IsProcess(element, "OpenWith") || IsProcess(element, "AppResolverUX");

#if DEBUG
    private static void InspectNativePickerChildren(AutomationElement picker, StringBuilder report, ref int count)
    {
        var nativeHandle = new IntPtr(picker.Current.NativeWindowHandle);
        _ = GetWindowThreadProcessId(nativeHandle, out uint processId);
        if (nativeHandle == IntPtr.Zero || processId != (uint)picker.Current.ProcessId || !IsPickerProcess(picker)) return;
        var children = new List<IntPtr>();
        _ = EnumChildWindows(nativeHandle, (child, _) =>
        {
            children.Add(child);
            return children.Count < 128;
        }, IntPtr.Zero);
        report.Append("APP PICKER NATIVE CHILDREN Count=").Append(children.Count).AppendLine();
        foreach (IntPtr child in children)
        {
            // 列挙中に HWND が再利用されても、選択画面に属さない新しいウィンドウは読み取りません。
            if (!IsChild(nativeHandle, child)) continue;
            uint childThread = GetWindowThreadProcessId(child, out uint childProcess);
            var className = new StringBuilder(256);
            _ = GetClassNameW(child, className, className.Capacity);
            report.Append("NATIVE CHILD HWND=0x").Append(child.ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" PID=").Append(childProcess).Append(" Thread=").Append(childThread)
                .Append(" Class=\"").Append(Escape(className.ToString())).AppendLine("\"");
            try
            {
                AutomationElement element = AutomationElement.FromHandle(child);
                InspectElement(element, 0, report, ref count, rawView: true);
            }
            catch (Exception exception) when (exception is ElementNotAvailableException or ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                report.Append("Native child UIA unavailable: ").AppendLine(exception.Message);
            }
        }
    }

    private static void AppendTopLevelMetadata(StringBuilder report)
    {
        report.AppendLine("TOP-LEVEL METADATA (no unrelated descendants)");
        report.Append("ForegroundNativeWindowHandle=0x").Append(GetForegroundWindow().ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture)).AppendLine();
        uint foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out uint foregroundProcess);
        string foregroundName;
        try
        {
            using Process process = Process.GetProcessById((int)foregroundProcess);
            foregroundName = process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            foregroundName = "unavailable";
        }
        report.Append("ForegroundThread=").Append(foregroundThread).Append(" PID=").Append(foregroundProcess)
            .Append(" Process=").Append(foregroundName).AppendLine();
        foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition))
        {
            try
            {
                var current = window.Current;
                string processName;
                try
                {
                    using Process process = Process.GetProcessById(current.ProcessId);
                    processName = process.ProcessName;
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    processName = "unavailable";
                }
                report.Append(current.ControlType.ProgrammaticName).Append(" Class=\"").Append(Escape(current.ClassName))
                    .Append("\" PID=").Append(current.ProcessId).Append(" Process=\"").Append(Escape(processName))
                    .Append("\" Name=\"").Append(Escape(current.Name)).Append("\" Offscreen=").Append(current.IsOffscreen).AppendLine();
                report.Append("  NativeWindowHandle=0x").Append(current.NativeWindowHandle.ToString("X", System.Globalization.CultureInfo.InvariantCulture)).AppendLine();
            }
            catch (ElementNotAvailableException) { report.AppendLine("Unavailable top-level element."); }
        }
    }
#endif

    private static bool IsSettingsProcess(AutomationElement element) => IsProcess(element, "SystemSettings");

    private static bool IsProcess(AutomationElement element, string name)
    {
        try
        {
            using Process process = Process.GetProcessById(element.Current.ProcessId);
            return process.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

#if DEBUG
    private static void InspectElement(AutomationElement element, int depth, StringBuilder report, ref int count,
        bool includeNames = true, bool rawView = false)
    {
        if (count >= 5000 || depth > 35) return;
        try
        {
            var current = element.Current;
            string patterns = string.Join(",", element.GetSupportedPatterns().Select(pattern => pattern.ProgrammaticName));
            report.Append(' ', depth * 2).Append(current.ControlType.ProgrammaticName)
                .Append(" Name=\"").Append(includeNames ? Escape(current.Name) : "[omitted]").Append("\" Id=\"").Append(Escape(current.AutomationId))
                .Append("\" Class=\"").Append(Escape(current.ClassName)).Append("\" PID=").Append(current.ProcessId)
                .Append(" Enabled=").Append(current.IsEnabled).Append(" Offscreen=").Append(current.IsOffscreen)
                .Append(" NativeWindowHandle=0x").Append(current.NativeWindowHandle.ToString("X", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" KeyboardFocusable=").Append(current.IsKeyboardFocusable).Append(" HasKeyboardFocus=").Append(current.HasKeyboardFocus)
                .Append(" Bounds=").Append(current.BoundingRectangle).Append(" Patterns=").Append(patterns);
            if (element.TryGetCurrentPattern(ScrollPattern.Pattern, out object? scroll))
            {
                var state = ((ScrollPattern)scroll).Current;
                report.Append(" VerticalScrollable=").Append(state.VerticallyScrollable)
                    .Append(" VerticalPercent=").Append(state.VerticalScrollPercent).Append(" VerticalViewSize=").Append(state.VerticalViewSize);
            }
            report.AppendLine();
            count++;
            TreeWalker walker = rawView ? TreeWalker.RawViewWalker : TreeWalker.ControlViewWalker;
            AutomationElement? child = walker.GetFirstChild(element);
            while (child is not null && count < 5000)
            {
                InspectElement(child, depth + 1, report, ref count, includeNames, rawView);
                child = walker.GetNextSibling(child);
            }
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException)
        {
            report.Append(' ', depth * 2).Append("Unavailable element: ").AppendLine(exception.Message);
        }
    }

    private static string Escape(string value) => value.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static bool IsWithin(AutomationElement element, AutomationElement ancestor)
    {
        AutomationElement? current = element;
        for (int level = 0; level < 40 && current is not null; level++)
        {
            if (SameElement(current, ancestor)) return true;
            current = TreeWalker.ControlViewWalker.GetParent(current);
        }
        return false;
    }

    private static void AddDiagnosticScope(List<AutomationElement> scopes, AutomationElement candidate)
    {
        if (scopes.Any(scope => IsWithin(candidate, scope))) return;
        scopes.RemoveAll(scope => IsWithin(scope, candidate));
        scopes.Add(candidate);
    }
#endif

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint thread, uint targetThread, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(IntPtr message, IntPtr window, uint minMessage, uint maxMessage, uint flags);

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr window, StringBuilder className, int maxCount);
}
