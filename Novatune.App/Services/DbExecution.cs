using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Novatune.App.Services;

/// <summary>
/// The one implementation of the DB execution policy (GLOSSARY: DB execution policy):
/// a gate serialises DB work + cache mutation, Task.Run keeps SQLite off the UI
/// thread, and each caller declares its own failure policy — swallow into a
/// fallback, rethrow (the playlist crash guard), or fire-and-forget.
/// </summary>
internal static class DbExecution
{
    /// <summary>Runs dbWork under the gate; failures are logged and replaced by <paramref name="fallback"/>.</summary>
    public static async Task<T> TryRunAsync<T>(SemaphoreSlim gate, string operation, Func<T> dbWork, Action<T>? onSuccess, T fallback)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = await Task.Run(dbWork).ConfigureAwait(false);
            onSuccess?.Invoke(result);
            return result;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to {operation}: {ex.Message}");
            return fallback;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Runs dbWork under the gate; failures are logged and rethrown (crash-guard paths).</summary>
    public static async Task<T> RunAsync<T>(SemaphoreSlim gate, string operation, Func<T> dbWork, Action<T>? onSuccess)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = await Task.Run(dbWork).ConfigureAwait(false);
            onSuccess?.Invoke(result);
            return result;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to {operation}: {ex.Message}");
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Fire-and-forget DB write under the gate; failures are logged and swallowed.</summary>
    public static void FireAndForget(SemaphoreSlim gate, string operation, Action dbWork)
    {
        _ = Task.Run(async () =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                dbWork();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to {operation}: {ex.Message}");
            }
            finally
            {
                gate.Release();
            }
        });
    }
}
