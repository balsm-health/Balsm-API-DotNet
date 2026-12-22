using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Balsm.Auth.Tests;

/// <summary>
/// Deleting an account removes the email-keyed auth records that hold its
/// address: lockout rows and pending sign-in codes. The purge job and the
/// immediate (dev) deletion both go through this eraser.
/// </summary>
public sealed class AccountAuthEraserEmailRecordsTests : IDisposable
{
    private readonly AuthTestDatabase _database = new();

    public void Dispose() => _database.Dispose();

    private async Task<List<string>> LockoutIdsAsync() =>
        await _database.Db.AccountLockouts.AsNoTracking().Select(l => l.Identifier).OrderBy(i => i).ToListAsync();

    [Fact]
    public async Task Erase_RemovesLockoutsForDottedAndUndottedGmailSpellings()
    {
        var doomed = Guid.NewGuid();
        _database.Db.UserIdentities.Add(UserIdentity.CreateEmail(doomed, "Jane.Doe+x@Gmail.com"));
        // Canonical form, the typed form, and a non-Gmail-folded stray spelling.
        foreach (var id in new[] { "janedoe@gmail.com", "jane.doe+x@gmail.com" })
            _database.Db.AccountLockouts.Add(AccountLockout.Create(id, "email"));
        _database.Db.AccountLockouts.Add(AccountLockout.Create("other@example.test", "email"));
        await _database.Db.SaveChangesAsync();

        await new AccountAuthEraser(_database.Db).EraseForAccountAsync(doomed);

        (await LockoutIdsAsync()).Should().Equal("other@example.test");
    }

    [Fact]
    public async Task Erase_KeepsAnotherUsersLockout()
    {
        var doomed = Guid.NewGuid();
        var survivor = Guid.NewGuid();
        _database.Db.UserIdentities.Add(UserIdentity.CreateEmail(doomed, "gone@example.test"));
        _database.Db.UserIdentities.Add(UserIdentity.CreateEmail(survivor, "stay@example.test"));
        _database.Db.AccountLockouts.Add(AccountLockout.Create("gone@example.test", "email"));
        _database.Db.AccountLockouts.Add(AccountLockout.Create("stay@example.test", "email"));
        await _database.Db.SaveChangesAsync();

        await new AccountAuthEraser(_database.Db).EraseForAccountAsync(doomed);

        (await LockoutIdsAsync()).Should().Equal("stay@example.test");
    }

    [Fact]
    public async Task Erase_OnlyRemovesEmailTypedLockouts()
    {
        var doomed = Guid.NewGuid();
        _database.Db.UserIdentities.Add(UserIdentity.CreateEmail(doomed, "gone@example.test"));
        _database.Db.AccountLockouts.Add(AccountLockout.Create("gone@example.test", "email"));
        _database.Db.AccountLockouts.Add(AccountLockout.Create("somehandle", "handle"));
        await _database.Db.SaveChangesAsync();

        await new AccountAuthEraser(_database.Db).EraseForAccountAsync(doomed);

        (await _database.Db.AccountLockouts.AsNoTracking().Select(l => l.IdentifierType).ToListAsync())
            .Should().Equal("handle");
    }

    [Fact]
    public async Task Erase_RemovesPendingOtpChallengesForItsAddresses_KeepsOthers()
    {
        var doomed = Guid.NewGuid();
        _database.Db.UserIdentities.Add(UserIdentity.CreateEmail(doomed, "gone@example.test"));
        _database.Db.OtpChallenges.Add(OtpChallenge.Create("gone@example.test", "h1", DateTime.UtcNow.AddMinutes(10)));
        _database.Db.OtpChallenges.Add(OtpChallenge.Create("stay@example.test", "h2", DateTime.UtcNow.AddMinutes(10)));
        await _database.Db.SaveChangesAsync();

        await new AccountAuthEraser(_database.Db).EraseForAccountAsync(doomed);

        (await _database.Db.OtpChallenges.AsNoTracking().Select(c => c.EmailNormalized).ToListAsync())
            .Should().Equal("stay@example.test");
    }

    [Fact]
    public async Task Erase_RemovesSubjectKeyedLockoutsForItsGoogleAndAppleIdentities()
    {
        var doomed = Guid.NewGuid();
        _database.Db.UserIdentities.Add(UserIdentity.Create(doomed, "google", "g-sub-1", null));
        _database.Db.UserIdentities.Add(UserIdentity.Create(doomed, "apple", "a-sub-1", null));
        _database.Db.AccountLockouts.Add(AccountLockout.Create("g-sub-1", "google_sub"));
        _database.Db.AccountLockouts.Add(AccountLockout.Create("a-sub-1", "apple_sub"));
        _database.Db.AccountLockouts.Add(AccountLockout.Create("g-sub-2", "google_sub"));
        await _database.Db.SaveChangesAsync();

        await new AccountAuthEraser(_database.Db).EraseForAccountAsync(doomed);

        (await LockoutIdsAsync()).Should().Equal("g-sub-2");
    }
}
