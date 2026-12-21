#if STORE_BUILD
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;

namespace ImageViewer.Helpers.Resident;

/// <summary>
/// Store 版（MSIX）のサインイン時の常駐です。マニフェストの windows.startupTask（TaskId は <see cref="TaskId"/>）を、
/// 設定の「常駐する」に合わせて有効・無効にします。GitHub 版は HKCU の Run を使います（<see cref="ResidentService.SetAutostart"/>）。
/// </summary>
internal static class StoreStartupTask
{
    public const string TaskId = "ResidentAtSignIn";

    /// <summary>このプロセスが、サインイン時のスタートアップ タスクとして起動されたかどうか。</summary>
    /// <remarks>スタートアップ タスクはコマンドラインの引数を渡せないため、起動の種類で見分けます。</remarks>
    public static bool WasLaunchedAtSignIn()
    {
        try
        {
            return AppInstance.GetActivatedEventArgs()?.Kind == ActivationKind.StartupTask;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            // パッケージの外から起動されたときなどは、通常の起動として扱います。
            return false;
        }
    }

    /// <summary>スタートアップ タスクを有効・無効にし、変更後の状態を返します。</summary>
    /// <remarks>
    /// 利用者が Windows の設定（アプリ → スタートアップ）やタスク マネージャーで無効にした場合（DisabledByUser）は、
    /// アプリからは有効にできません。そのときは呼び出し側が、Windows の設定で有効にするよう案内します。
    /// </remarks>
    public static async Task<StartupTaskState> SetEnabledAsync(bool enable)
    {
        StartupTask task = await StartupTask.GetAsync(TaskId);
        if (enable)
        {
            if (task.State is StartupTaskState.Disabled) return await task.RequestEnableAsync();
            return task.State;
        }

        if (task.State is StartupTaskState.Enabled) task.Disable();
        return task.State;
    }
}
#endif
