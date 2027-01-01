using Images.Services;
using Microsoft.Data.Sqlite;

namespace Images.Tests;

/// <summary>
/// V140-367: window tests build real windows on the shared settings, which remember sizes, panes,
/// recent folders and toggles. This puts the store back after the class, so a class's tests don't
/// change what the next class starts from. Use it only on a class whose collection runs alone.
/// </summary>
public sealed class SettingsRestoreFixture : IDisposable
{
    private readonly SqliteConnection? _snapshot = SettingsService.Instance.TakeSnapshot();

    public void Dispose()
    {
        if (_snapshot is null)
            return;

        SettingsService.Instance.RestoreSnapshot(_snapshot);
        _snapshot.Dispose();
    }
}
