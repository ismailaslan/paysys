using Microsoft.EntityFrameworkCore;
using Paysys.DAL.Entities;
using Paysys.BLL.Exceptions;
using Paysys.DAL.Persistence;
using Paysys.Shared.BankRouting;

namespace Paysys.BLL.Services;

public class TransactionProcessingService
{
    private readonly PaysysDbContext _db;
    private readonly IExchangeRateProvider _exchangeRateProvider;
    private readonly CardToAccountResolver _cardToAccountResolver;
    private readonly CrossBankRoutingClient _crossBankRoutingClient;
    private readonly TransactionAuditLogService _auditLog;
    private readonly PayeeGrantStore? _grants;

    public TransactionProcessingService(
        PaysysDbContext db,
        IExchangeRateProvider exchangeRateProvider,
        CardToAccountResolver cardToAccountResolver,
        CrossBankRoutingClient crossBankRoutingClient,
        TransactionAuditLogService auditLog,
        PayeeGrantStore? grants = null)
    {
        _grants = grants;
        _db = db;
        _exchangeRateProvider = exchangeRateProvider;
        _cardToAccountResolver = cardToAccountResolver;
        _crossBankRoutingClient = crossBankRoutingClient;
        _auditLog = auditLog;
    }

    // A product limit, not a database one: numeric(18,2) holds far more, but this leaves
    // headroom so a credit cannot overflow a balance either.
    public const decimal MaxTransactionAmount = 1_000_000_000_000m;

    public async Task<Transaction> ProcessAsync(
        Guid requestingUserId,
        string sourceCardToken,
        Guid destinationAccountId,
        decimal amount,
        string idempotencyKey)
    {
        // Checked before anything else - ownership included - because the amount ends up in
        // numeric(18,2) columns (the Transaction, the balances, and the audit entry written
        // when a spend is denied). A value that doesn't fit used to fail at save time as a 500,
        // and one with more than two decimals was silently rounded by the database while the
        // in-memory balance moved by the unrounded value.
        if (amount <= 0 || amount > MaxTransactionAmount)
            throw new ArgumentOutOfRangeException(nameof(amount), $"Amount must be greater than 0 and at most {MaxTransactionAmount:N0}.");

        if (decimal.Round(amount, 2) != amount)
            throw new ArgumentOutOfRangeException(nameof(amount), "Amount must have at most 2 decimal places.");

        var existing = await _db.Transactions.SingleOrDefaultAsync(t => t.IdempotencyKey == idempotencyKey);
        if (existing is not null)
            return await ReplayAsync(existing, requestingUserId, amount, destinationAccountId);

        // The card IS the source - there is no separately-chosen source account
        // to disagree with it, so the old ownership-mismatch check this replaced
        // (CardTokenOwnershipException) is no longer reachable and has been removed.
        CardResolution resolution;
        try
        {
            resolution = await _cardToAccountResolver.ResolveAsync(sourceCardToken);
        }
        catch (CardNotFoundException)
        {
            // No account, no owner: not an access denial. Only a fingerprint of what was
            // presented is stored, because the field is sometimes filled with a card number.
            await _auditLog.RecordRejectedAttemptAsync(
                requestingUserId, AuditActionTypes.RejectedCardTokenUnknown,
                cardTokenRef: CardTokenFingerprint.Of(sourceCardToken));
            throw;
        }

        var (sourceCardTokenEntity, sourceAccount, sourceBank) = resolution;
        var sourceAccountId = sourceAccount.Id;

        // Holding a token is not enough: the caller must own the account it
        // resolves to. Checked before anything else happens so a rejection can
        // never follow a bank call or a write.
        if (sourceAccount.OwnerId != requestingUserId)
        {
            // No Transaction row will ever exist for this attempt, so no TransactionId.
            // Saved here, on its own, because the method is about to abort.
            await _auditLog.RecordAccessDeniedAsync(
                requestingUserId, AuditActionTypes.AccessDeniedTransaction, sourceAccountId,
                amount: amount, currency: sourceAccount.Currency, cardTokenRef: sourceCardToken);
            throw new AccountAccessDeniedException(sourceAccountId);
        }

        // Only the owner reaches this line, so naming the card's status tells nobody anything.
        if (sourceCardTokenEntity.Status != CardStatus.Active)
            throw new CardNotUsableException(sourceCardTokenEntity.Status);

        var destinationAccount = await _db.Accounts.SingleOrDefaultAsync(a => a.Id == destinationAccountId)
            ?? throw new AccountNotFoundException(destinationAccountId);

        if (sourceAccount.ClientType == ClientType.Business)
            throw new BusinessAccountCannotBeSourceException(sourceAccountId);

        // The payer's PIN is checked before this method is called (PaymentEndpoints: create the
        // pending payment, then confirm it with the PIN), so nothing PIN-related is needed here.

        // The transaction's currency is always the source account's currency -
        // there is no longer an externally-supplied currency to validate against
        // it, since the caller can't know the source account's currency until
        // after the card is resolved (server-side). The old CurrencyMismatchException
        // check this replaced is no longer reachable and has been removed.
        var currency = sourceAccount.Currency;

        var fromAccountRef = sourceAccountId.ToString();
        var toAccountRef = destinationAccountId.ToString();

        var destinationBank = await _db.Banks.SingleOrDefaultAsync(b => b.Id == destinationAccount.BankId)
            ?? throw new InvalidOperationException(
                $"Account '{destinationAccount.Id}' references Bank '{destinationAccount.BankId}', which does not exist. This should be structurally impossible given the FK constraint.");

        BankApprovalResponse? crossBankApproval = null;
        if (sourceBank.Id != destinationBank.Id)
        {
            try
            {
                crossBankApproval = await _crossBankRoutingClient.RequestApprovalAsync(
                    destinationBank, amount, fromAccountRef, toAccountRef);

                // Success here means the routing call itself completed - even a
                // decline is a real answer from the bank. The decline outcome
                // shows up on the TransactionCreated entry below instead.
                //
                // Saved immediately rather than with the final SaveChangesAsync: the
                // bank has already answered, and the rate lookup, Transaction
                // construction, or fraud query below can all throw, which would drop
                // this entry with the request's DbContext. TransactionId is null for
                // the same reason as in the catch block - it is a real FK and the
                // Transaction row is not saved yet.
                await _auditLog.AppendAndSaveAsync(new NewAuditEntry(
                    null, "CrossBankRouting", amount, currency, fromAccountRef, toAccountRef,
                    sourceCardTokenEntity.Token, sourceAccount.TerminalId, "Success",
                    ActorUserId: requestingUserId));
            }
            catch (CrossBankRoutingException)
            {
                // No Transaction row will ever exist for this attempt - TransactionId
                // must be null (it's a real FK) rather than a dangling reference.
                // This audit write has to happen now, on its own, since the method
                // is about to abort and there's no later SaveChangesAsync to ride along with.
                await _auditLog.AppendAndSaveAsync(new NewAuditEntry(
                    null, "CrossBankRouting", amount, currency, fromAccountRef, toAccountRef,
                    sourceCardTokenEntity.Token, sourceAccount.TerminalId, "Failed",
                    ActorUserId: requestingUserId));
                throw;
            }
        }

        var exchangeRate = sourceAccount.Currency == destinationAccount.Currency
            ? 1m
            : await _exchangeRateProvider.GetRateAsync(sourceAccount.Currency, destinationAccount.Currency);

        var convertedAmount = Math.Round(amount * exchangeRate, 2, MidpointRounding.ToEven);

        // A payment code can carry an amount; if this payer looked up such a code for this account,
        // the amount they pay (as the destination receives it) must be exactly that.
        var requiredAmount = _grants?.Get(requestingUserId, destinationAccountId);
        if (requiredAmount is not null && convertedAmount != requiredAmount.Value)
            throw new RequiredAmountException(requiredAmount.Value, destinationAccount.Currency);

        var transaction = new Transaction(
            Guid.NewGuid(),
            amount,
            currency,
            sourceAccountId,
            destinationAccountId,
            idempotencyKey,
            convertedAmount,
            destinationAccount.Currency,
            exchangeRate,
            sourceCardTokenEntity.Id);

        _db.Transactions.Add(transaction);

        string? flagReason = null;
        Func<Task>? creditDestination = null;

        if (sourceAccount.Balance < transaction.Amount)
        {
            transaction.MarkFailed("Insufficient funds");
        }
        else if (crossBankApproval is { Approved: false })
        {
            transaction.MarkFailed(crossBankApproval.Reason ?? "Cross-bank transfer was declined by the destination bank.");
        }
        else
        {
            // Fraud rules only matter on the path that would otherwise succeed -
            // query existing ledger rows (this attempt hasn't been written yet)
            // before deciding completion, so a flagged transaction still completes.
            flagReason = await EvaluateFraudRulesAsync(sourceAccountId, transaction.Amount, transaction.CreatedAt);

            sourceAccount.Debit(transaction.Amount);

            // The payer's balance keeps its version check (that is what stops an overdraft). The
            // destination only ever receives money, so it is credited with one atomic
            // "balance = balance + amount" inside the save's transaction. Many payments to one
            // merchant therefore no longer clash on that row, and none can overwrite another's credit.
            var credit = transaction.ConvertedAmount;
            var cardId = sourceCardTokenEntity.Id;
            creditDestination = async () =>
            {
                // The status was read at the top of this method; the owner or the bank may have
                // paused or blocked the card since (the bank call above can take a while). This
                // no-op update takes the card's row lock and only matches while the card is still
                // Active, so a status change either waits for this payment to commit or is seen
                // here, and the whole save rolls back.
                var stillActive = await _db.CardTokens
                    .Where(c => c.Id == cardId && c.Status == CardStatus.Active)
                    .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, c => c.Status));
                if (stillActive == 0)
                {
                    var current = await _db.CardTokens.AsNoTracking()
                        .Where(c => c.Id == cardId)
                        .Select(c => c.Status)
                        .SingleAsync();
                    throw new CardNotUsableException(current);
                }

                await _db.Accounts
                    .Where(a => a.Id == destinationAccountId)
                    .ExecuteUpdateAsync(set => set.SetProperty(a => a.Balance, a => a.Balance + credit));
            };
            transaction.MarkCompleted();
        }

        // Every attempt writes here regardless of outcome (completed, failed, or
        // flagged), so future fraud-rule evaluations have this attempt to find.
        _db.FraudCheckLedgers.Add(new FraudCheckLedger(
            Guid.NewGuid(), sourceAccountId, transaction.Id, transaction.Amount, transaction.CreatedAt));

        var result = transaction.Status == TransactionStatus.Failed
            ? "Failed"
            : flagReason is not null ? "Flagged" : "Success";

        try
        {
            // Appended and saved through the audit service so the append happens under the
            // chain lock, atomically with the Transaction, ledger row and balance changes above.
            await _auditLog.AppendAndSaveAsync(new NewAuditEntry(
                transaction.Id, "TransactionCreated", transaction.Amount, transaction.Currency,
                fromAccountRef, toAccountRef, sourceCardTokenEntity.Token, sourceAccount.TerminalId,
                result, flagReason, requestingUserId), creditDestination);
        }
        catch (CardNotUsableException)
        {
            // The card changed status after the check at the top; the save rolled back. Drop the
            // tracked debit and Transaction so nothing can save them later on this context.
            _db.ChangeTracker.Clear();
            throw;
        }
        catch (DbUpdateException ex) when (UniqueViolation.IsOn(ex, UniqueViolation.TransactionIdempotencyKeyIndex))
        {
            // Another request with the same key committed between our check at the top and
            // this save (the chain lock serializes the saves, so exactly one wins). Nothing of
            // ours was written - the whole save rolled back. Drop the tracked state that was
            // about to be saved (the new Transaction, the balance changes) so it can never be
            // retried by accident, then answer this request the way any replay is answered:
            // with the winner's transaction.
            _db.ChangeTracker.Clear();
            var winner = await _db.Transactions.AsNoTracking().SingleAsync(t => t.IdempotencyKey == idempotencyKey);
            return await ReplayAsync(winner, requestingUserId, amount, destinationAccountId);
        }

        // The code's amount has been paid; the binding is used up.
        if (transaction.Status == TransactionStatus.Completed)
            _grants?.Clear(requestingUserId, destinationAccountId);

        return transaction;
    }

    // A replay hands back a stored result, so it needs the same ownership check as a fresh
    // spend - otherwise knowing a key would be enough to read someone else's transaction.
    // Used both when the key is already stored at the start of the request and when a
    // concurrent request stores it first.
    //
    // The amount and destination are then compared with the stored transaction, after the
    // ownership check so a non-owner learns nothing about it. A key reused for a different
    // payment is refused rather than answered with the old result.
    private async Task<Transaction> ReplayAsync(Transaction existing, Guid requestingUserId, decimal amount, Guid destinationAccountId)
    {
        var ownsSource = await _db.Accounts.AnyAsync(a =>
            a.Id == existing.SourceAccountId && a.OwnerId == requestingUserId);

        if (!ownsSource)
        {
            // A real transaction exists here, so the entry links to it.
            await _auditLog.RecordAccessDeniedAsync(
                requestingUserId, AuditActionTypes.AccessDeniedReplay, existing.SourceAccountId,
                transactionId: existing.Id, amount: existing.Amount, currency: existing.Currency);
            throw new AccountAccessDeniedException(existing.SourceAccountId);
        }

        if (existing.Amount != amount || existing.DestinationAccountId != destinationAccountId)
            throw new IdempotencyKeyReusedException();

        return existing;
    }

    private const decimal HighValueThreshold = 10000m;
    private static readonly TimeSpan RapidRepeatWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HighValueRepeatWindow = TimeSpan.FromMinutes(1);

    private async Task<string?> EvaluateFraudRulesAsync(Guid sourceAccountId, decimal amount, DateTimeOffset now)
    {
        var flags = new List<string>();

        var rapidRepeatExists = await _db.FraudCheckLedgers.AnyAsync(f =>
            f.AccountId == sourceAccountId &&
            f.TimestampUtc >= now - RapidRepeatWindow &&
            f.TimestampUtc <= now + RapidRepeatWindow);
        if (rapidRepeatExists)
        {
            flags.Add("RapidRepeat");
        }

        if (amount >= HighValueThreshold)
        {
            var highValueRepeatExists = await _db.FraudCheckLedgers.AnyAsync(f =>
                f.AccountId == sourceAccountId &&
                f.Amount >= HighValueThreshold &&
                f.TimestampUtc >= now - HighValueRepeatWindow &&
                f.TimestampUtc <= now + HighValueRepeatWindow);
            if (highValueRepeatExists)
            {
                flags.Add("HighValueRepeat");
            }
        }

        return flags.Count == 0 ? null : string.Join(",", flags);
    }
}
