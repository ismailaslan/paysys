using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paysys.Api.Auth;
using Paysys.Api.Diagnostics;
using Paysys.BLL.Services;
using Paysys.DAL.Entities;
using Paysys.DAL.Persistence;
using Paysys.Shared.Audit;

namespace Paysys.Api.Endpoints;

public static class AuditEndpoints
{
    public static WebApplication MapAuditEndpoints(this WebApplication app)
    {
        // Read-only: reports the newest scheduled check by any instance, it does not start one. Admin only -
        // it says whether the audit trail can be trusted.
        app.MapGet("/api/audit/integrity", async (AuditChainStatus status, PaysysDbContext db, CancellationToken cancellationToken) =>
        {
            var latest = await AuditChainVerificationService.LatestAsync(status, db, cancellationToken);
            return latest is null
                ? Results.Json(new { message = "No check has completed yet." }, statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(latest);
        }).RequireAuthorization(AuthPolicies.Admin);

        // The 100 most recent entries the caller caused (all entries for an admin).
        app.MapGet("/api/audit/entries", async (ClaimsPrincipal user, PaysysDbContext db) =>
        {
            var userId = user.GetUserId();
            if (userId is null)
                return Results.Unauthorized();

            var isAdmin = user.IsAdmin();

            // A bank login also sees the card activity on accounts held at its bank (DR-026).
            var bankAccountRefs = new List<string>();
            if (user.IsInRole(AuthRoles.Bank))
            {
                var bankId = await db.Accounts.AsNoTracking()
                    .Where(a => a.OwnerId == userId.Value && a.AccountType == AccountType.Bank)
                    .Select(a => (int?)a.BankId)
                    .FirstOrDefaultAsync();
                if (bankId is not null)
                    bankAccountRefs = (await db.Accounts.AsNoTracking()
                        .Where(a => a.BankId == bankId.Value)
                        .Select(a => a.Id)
                        .ToListAsync()).Select(id => id.ToString()).ToList();
            }
            string[] bankCardActions =
            [
                AuditActionTypes.CardTokenized, AuditActionTypes.CardPaused, AuditActionTypes.CardResumed,
                AuditActionTypes.CardClosed, AuditActionTypes.CardBlocked, AuditActionTypes.CardUnblocked,
                AuditActionTypes.CardConfirmed, AuditActionTypes.CardRejected,
            ];

            var entries = await db.TransactionAuditLogs.AsNoTracking()
                .Where(e => isAdmin || e.ActorUserId == userId.Value
                    || (bankAccountRefs.Count > 0 && bankCardActions.Contains(e.ActionType) && bankAccountRefs.Contains(e.FromAccountRef!)))
                .OrderByDescending(e => e.TimestampUtc)
                .Take(100)
                .ToListAsync();

            // Account references show as names where the caller may see the account.
            var accountNames = await db.Accounts.AsNoTracking()
                .Where(a => isAdmin || a.OwnerId == userId.Value || bankAccountRefs.Contains(a.Id.ToString()))
                .ToDictionaryAsync(a => a.Id.ToString(), a => a.Name);

            string? NameOf(string? reference) => reference is null ? null : accountNames.GetValueOrDefault(reference, reference);

            return Results.Ok(entries.Select(e => new AuditEntryResponse(
                e.TimestampUtc, e.ActionType, e.Result, e.Amount, e.Currency,
                NameOf(e.FromAccountRef), NameOf(e.ToAccountRef), e.CardTokenRef, e.FlagReason)));
        }).RequireAuthorization();

        return app;
    }
}
