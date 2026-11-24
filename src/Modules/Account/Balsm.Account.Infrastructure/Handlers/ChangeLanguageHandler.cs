using Balsm.Account.Application.Commands;
using Balsm.Account.Domain;
using Balsm.Account.Infrastructure.Data;
using Balsm.SharedKernel.Results;
using MediatR;

namespace Balsm.Account.Infrastructure.Handlers;

public sealed class ChangeLanguageHandler(AccountDbContext db) : IRequestHandler<ChangeLanguageCommand, Result>
{
    public async Task<Result> Handle(ChangeLanguageCommand cmd, CancellationToken ct)
    {
        var account = await db.UserAccounts.FindAsync([cmd.UserId], ct);

        if (account is null)
            return Result.Failure(AccountErrors.NotFound);

        account.ChangeLanguage(cmd.Language);
        await db.SaveChangesAsync(ct);

        return Result.Success();
    }
}
