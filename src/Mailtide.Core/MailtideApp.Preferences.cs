using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    public async Task<string?> GetPreferenceAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await _db.Preferences
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.Key == key, cancellationToken)
                .ConfigureAwait(false);
            return record?.Value;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task SetPreferenceAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One parameterized statement. A second window may have changed
            // the value since we last read it. A failed write must never stay
            // tracked for replay by an unrelated SaveChanges.
            var written = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO Preferences ("Key", "Value") VALUES ({key}, {value})
                ON CONFLICT("Key") DO UPDATE SET "Value" = excluded."Value"
                """, cancellationToken).ConfigureAwait(false);
            if (written != 1) throw new IOException("The preference was not saved.");
        }
        finally
        {
            _dbGate.Release();
        }
    }
}
