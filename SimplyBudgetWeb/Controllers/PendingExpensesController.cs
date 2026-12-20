using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SimplyBudgetShared.Data;
using SimplyBudgetShared.Utilities;
using SimplyBudgetWeb.Data;
using SimplyBudgetWeb.Services;
using SimplyBudgetWeb.Utilities;

namespace SimplyBudgetWeb.Controllers;

/// <summary>
/// Manages pending expenses: receipts/transactions that have occurred but have not yet been
/// categorized (or split) into a real expense item. This is a web-only concept and does not
/// exist in the desktop client.
/// </summary>
[ApiController]
[Route("api/pending-expenses")]
public class PendingExpensesController(
    BudgetWebContext context,
    IBudgetMonthUpdateNotifier? budgetMonthUpdateNotifier = null,
    IBudgetMonthDataCache? budgetMonthDataCache = null) : ControllerBase
{
    private const string ConcurrencyConflictMessage = "This pending expense was changed by another user. Refresh and try again.";
    private readonly IBudgetMonthUpdateNotifier budgetMonthUpdates = budgetMonthUpdateNotifier ?? NullBudgetMonthUpdateNotifier.Instance;
    private readonly IBudgetMonthDataCache monthDataCache = budgetMonthDataCache ?? NullBudgetMonthDataCache.Instance;

    [HttpGet]
    public async Task<PendingExpenseDto[]> GetAll(
        [FromQuery] DateTime? month = null,
        [FromQuery] string? search = null,
        [FromQuery] int? assigneeId = null)
    {
        var monthDate = month?.StartOfMonth();
        var searchText = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var cacheVariant = BuildCacheVariant(searchText, assigneeId);

        return await monthDataCache.GetOrCreateAsync(
            scope: "pending-expenses",
            month: monthDate,
            cacheVariant: cacheVariant,
            valueFactory: async () =>
            {
                var query = context.PendingExpenses
                    .Include(x => x.Assignee)
                    .Include(x => x.SuggestedCategory)
                    .AsQueryable();

                if (monthDate.HasValue)
                {
                    var start = monthDate.Value;
                    var end = start.EndOfMonth();
                    query = query.Where(x => x.Date >= start && x.Date <= end);
                }

                if (searchText is not null)
                    query = ApplySearchFilter(query, searchText);

                if (assigneeId.HasValue)
                    query = query.Where(x => x.AssigneeId == assigneeId.Value);

                // Oldest first: pending expenses are worked off like a queue.
                var items = await query
                    .OrderBy(x => x.Date)
                    .ThenBy(x => x.ID)
                    .ToListAsync();

                var matchingSupplementalRecords = Array.Empty<Receipt>();
                var debits = items.Where(x => x.IsDebit).ToArray();
                if (debits.Length > 0)
                {
                    var amounts = debits.Select(x => x.Amount).Distinct().ToArray();
                    var earliestDate = debits.Min(x => ReceiptMatchWindow.Start(x.Date));
                    var latestDate = debits.Max(x => ReceiptMatchWindow.End(x.Date));
                    var linkedReceiptIds = context.ReceiptExpenseLinks.Select(x => x.ReceiptId);
                    matchingSupplementalRecords = await context.Receipts
                        .Where(x => x.TotalAmountCents.HasValue &&
                            amounts.Contains(x.TotalAmountCents.Value) &&
                            x.TransactionDate >= earliestDate && x.TransactionDate <= latestDate &&
                            !linkedReceiptIds.Contains(x.Id))
                        .ToArrayAsync();
                }

                return items.Select(item =>
                {
                    if (!item.IsDebit)
                        return ToDto(item);
                    var matches = matchingSupplementalRecords.Where(record =>
                        ReceiptMatchWindow.IsMatch(record.TransactionDate, record.TotalAmountCents, item.Date, item.Amount));
                    return ToDto(item) with
                    {
                        HasMatchingReceipt = matches.Any(record => !record.IsExpenseNote),
                        HasMatchingExpenseNote = matches.Any(record => record.IsExpenseNote),
                    };
                }).ToArray();
            });
    }

    [HttpGet("oldest-month")]
    public async Task<OldestPendingExpenseMonthDto> GetOldestMonth()
    {
        var oldestDate = await context.PendingExpenses
            .OrderBy(x => x.Date)
            .Select(x => (DateTime?)x.Date)
            .FirstOrDefaultAsync();

        DateTime? oldestMonth = oldestDate.HasValue
            ? oldestDate.Value.StartOfMonth()
            : null;

        return new OldestPendingExpenseMonthDto(oldestMonth);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<PendingExpenseDto>> GetById(int id)
    {
        var pending = await context.PendingExpenses
            .Include(x => x.Assignee)
            .Include(x => x.SuggestedCategory)
            .FirstOrDefaultAsync(x => x.ID == id);
        if (pending is null) return NotFound();

        return await ToDtoWithMatchesAsync(pending);
    }

    [HttpPut("{id}")]
    public async Task<ActionResult<PendingExpenseDto>> Update(int id, [FromBody] PendingExpenseUpdateRequest request)
    {
        // AsTracking() guarantees this entity is change-tracked (and its mutations below actually
        // saved) even if the context's default query tracking behavior has been set to NoTracking.
        var pending = await context.PendingExpenses
            .AsTracking()
            .Include(x => x.Assignee)
            .Include(x => x.SuggestedCategory)
            .FirstOrDefaultAsync(x => x.ID == id);
        if (pending is null) return NotFound();
        if (!TrySetOriginalVersion(pending, request.Version))
            return BadRequest("Version is required.");

        if (request.AssigneeId.HasValue &&
            !await context.PendingExpenseAssignees.AnyAsync(x => x.ID == request.AssigneeId.Value))
        {
            return BadRequest($"Assignee {request.AssigneeId} not found.");
        }

        pending.AssigneeId = request.AssigneeId;
        pending.Notes = request.Notes;
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(ConcurrencyConflictMessage);
        }
        monthDataCache.InvalidateMonth(pending.Date);

        // AssigneeId may have changed since the initial .Include(x => x.Assignee) load, so the
        // Assignee navigation may now be stale (pointing at the old assignee, or non-null when
        // it should be cleared). Explicitly refresh it to match the current AssigneeId; setting
        // the navigation directly keeps EF's IsLoaded tracking consistent (unlike forcing
        // IsLoaded = false on an already-loaded, non-null reference, which throws).
        pending.Assignee = request.AssigneeId.HasValue
            ? await context.PendingExpenseAssignees.FindAsync(request.AssigneeId.Value)
            : null;

        return await ToDtoWithMatchesAsync(pending);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var pending = await context.PendingExpenses
            .AsTracking()
            .FirstOrDefaultAsync(x => x.ID == id);
        if (pending is null) return NotFound();
        var requestVersion = Request.Headers.IfMatch.FirstOrDefault();
        if (!TrySetOriginalVersion(pending, requestVersion))
            return BadRequest("If-Match header with version is required.");

        context.PendingExpenses.Remove(pending);
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(ConcurrencyConflictMessage);
        }
        monthDataCache.InvalidateMonth(pending.Date);
        return NoContent();
    }

    /// <summary>
    /// Deletes every pending expense matching the given filters (the same filters used by
    /// <see cref="GetAll"/>), so "delete all" only discards what is currently visible to the user.
    /// Omitting both filters deletes every pending expense.
    /// </summary>
    [HttpDelete]
    public async Task<IActionResult> DeleteAll(
        [FromQuery] DateTime? month = null,
        [FromQuery] string? search = null,
        [FromQuery] int? assigneeId = null)
    {
        var query = context.PendingExpenses.AsQueryable();
        var searchText = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        if (month.HasValue)
        {
            var start = month.Value.StartOfMonth();
            var end = start.EndOfMonth();
            query = query.Where(x => x.Date >= start && x.Date <= end);
        }

        if (searchText is not null)
            query = ApplySearchFilter(query, searchText);

        if (assigneeId.HasValue)
            query = query.Where(x => x.AssigneeId == assigneeId.Value);

        var itemsToDelete = await query
            .AsTracking()
            .ToListAsync();

        context.PendingExpenses.RemoveRange(itemsToDelete);
        await context.SaveChangesAsync();
        monthDataCache.InvalidateMonths(itemsToDelete.Select(x => x.Date));
        return NoContent();
    }

    [HttpPost("reapply-rules")]
    public async Task<ActionResult<ReapplyPendingExpenseRulesResponse>> ReapplyRules()
    {
        var rules = await context.ExpenseCategoryRules
            .Where(x => x.RuleRegex != null)
            .OrderBy(x => x.ID)
            .ToListAsync();

        var pendingExpenses = await context.PendingExpenses
            .AsTracking()
            .ToListAsync();

        foreach (var pendingExpense in pendingExpenses)
        {
            var match = ExpenseCategoryRuleMatcher.Match(
                rules,
                pendingExpense.Description,
                isTransaction: pendingExpense.IsDebit,
                amount: pendingExpense.Amount);

            pendingExpense.SuggestedCategoryId = match.SuggestedCategoryId;

            // Never clobber notes a user has already written for this pending expense.
            if (match.Notes is not null && string.IsNullOrWhiteSpace(pendingExpense.Notes))
                pendingExpense.Notes = match.Notes;
        }

        await context.SaveChangesAsync();
        monthDataCache.InvalidateMonths(pendingExpenses.Select(x => x.Date));
        return Ok(new ReapplyPendingExpenseRulesResponse(pendingExpenses.Count));
    }

    /// <summary>
    /// Converts a pending expense into a real expense item (or income item, if it represents a
    /// credit), optionally split across multiple categories, and removes it from the pending list.
    /// </summary>
    [HttpPost("{id}/convert")]
    public async Task<IActionResult> Convert(int id, [FromBody] ConvertPendingExpenseRequest request)
    {
        var pending = await context.PendingExpenses
            .AsTracking()
            .FirstOrDefaultAsync(x => x.ID == id);
        if (pending is null) return NotFound();
        if (!TrySetOriginalVersion(pending, request.Version))
            return BadRequest("Version is required.");

        if (request.Items is null || request.Items.Length == 0)
            return BadRequest("At least one category item is required.");

        Receipt? receipt = null;
        if (request.ReceiptId.HasValue)
        {
            if (!pending.IsDebit)
                return BadRequest("Receipts can only be linked to pending expenses.");

            receipt = await context.Receipts
                .AsTracking()
                .FirstOrDefaultAsync(x => x.Id == request.ReceiptId.Value);
            if (receipt is null)
                return BadRequest("The selected receipt was not found.");
            if (await context.ReceiptExpenseLinks.AnyAsync(x => x.ReceiptId == receipt.Id))
                return Conflict("The selected receipt is already linked to an expense.");
        }

        var items = request.Items.Select(i => (i.Amount, i.ExpenseCategoryId)).ToArray();

        var convertedItemNotes = string.IsNullOrWhiteSpace(request.Notes)
            ? pending.Notes
            : request.Notes;

        ExpenseCategoryItem item;
        if (pending.IsDebit)
        {
            item = await context.AddTransaction(request.Description, request.Date, request.IgnoreBudget, items);
        }
        else
        {
            item = await context.AddIncome(request.Description, request.Date, request.IgnoreBudget, items);
        }
        item.Notes = convertedItemNotes;

        if (receipt is not null)
        {
            context.ReceiptExpenseLinks.Add(new ReceiptExpenseLink
            {
                ReceiptId = receipt.Id,
                ExpenseCategoryItemId = item.ID,
            });
        }

        context.PendingExpenses.Remove(pending);
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(ConcurrencyConflictMessage);
        }

        var changedMonths = new[] { pending.Date, item.Date }
            .Concat(receipt is null ? [] : ReceiptMatchWindow.AffectedMonths(receipt.TransactionDate));
        monthDataCache.InvalidateMonths(changedMonths);
        await budgetMonthUpdates.NotifyMonthsUpdated(changedMonths);
        return StatusCode(201);
    }

    private static string BuildCacheVariant(string? search, int? assigneeId)
        => $"search={search ?? string.Empty};assigneeId={assigneeId?.ToString() ?? string.Empty}";

    private async Task<PendingExpenseDto> ToDtoWithMatchesAsync(PendingExpense pending)
    {
        if (!pending.IsDebit)
            return ToDto(pending);
        var start = ReceiptMatchWindow.Start(pending.Date);
        var end = ReceiptMatchWindow.End(pending.Date);
        var linkedReceiptIds = context.ReceiptExpenseLinks.Select(x => x.ReceiptId);
        var matches = await context.Receipts
            .Where(x => x.TotalAmountCents == pending.Amount &&
                x.TransactionDate >= start && x.TransactionDate <= end &&
                !linkedReceiptIds.Contains(x.Id))
            .Select(x => x.IsExpenseNote)
            .ToArrayAsync();
        return ToDto(pending) with
        {
            HasMatchingReceipt = matches.Contains(false),
            HasMatchingExpenseNote = matches.Contains(true),
        };
    }

    private static PendingExpenseDto ToDto(PendingExpense p) => new(
        Id: p.ID,
        Version: System.Convert.ToBase64String(p.Version),
        Date: p.Date,
        Description: p.Description,
        Amount: p.Amount,
        IsDebit: p.IsDebit,
        Notes: p.Notes,
        AssigneeId: p.AssigneeId,
        AssigneeName: p.Assignee?.Name,
        SuggestedCategoryId: p.SuggestedCategoryId,
        SuggestedCategoryName: p.SuggestedCategory?.Name,
        SuggestedCategoryDescription: p.SuggestedCategory?.Description
    );

    private bool TrySetOriginalVersion(PendingExpense pending, string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;

        try
        {
            context.Entry(pending)
                .Property(x => x.Version)
                .OriginalValue = System.Convert.FromBase64String(version.Trim('"'));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static IQueryable<PendingExpense> ApplySearchFilter(IQueryable<PendingExpense> query, string search)
    {
        var searchText = search.Trim();
        var hasSearchAmount = SearchAmountParser.TryParseAmountInCents(searchText, out var searchAmountInCents);
        var searchAmountAbs = Math.Abs(searchAmountInCents);
        var searchAmountDigits = string.Concat(searchText.Where(char.IsDigit));

        return query.Where(x =>
            (x.Description != null && x.Description.Contains(searchText)) ||
            (x.SuggestedCategory != null && x.SuggestedCategory.Description != null && x.SuggestedCategory.Description.Contains(searchText)) ||
            (hasSearchAmount && searchAmountDigits.Length > 0 &&
             (Math.Abs(x.Amount) == searchAmountAbs ||
              ((Math.Abs(x.Amount) / 100).ToString() +
               (Math.Abs(x.Amount) % 100 < 10 ? "0" : string.Empty) +
               (Math.Abs(x.Amount) % 100).ToString()).Contains(searchAmountDigits))));
    }
}

public record PendingExpenseDto(
    int Id,
    string Version,
    DateTime Date,
    string? Description,
    int Amount,
    bool IsDebit,
    string? Notes,
    int? AssigneeId,
    string? AssigneeName,
    int? SuggestedCategoryId,
    string? SuggestedCategoryName,
    string? SuggestedCategoryDescription,
    bool HasMatchingReceipt = false,
    bool HasMatchingExpenseNote = false
);

public record OldestPendingExpenseMonthDto(DateTime? Month);

public record PendingExpenseUpdateRequest(int? AssigneeId, string? Notes, string Version);

public record ConvertPendingExpenseItemRequest(int ExpenseCategoryId, int Amount);

public record ConvertPendingExpenseRequest(
    string Description,
    DateTime Date,
    ConvertPendingExpenseItemRequest[] Items,
    string Version,
    bool IgnoreBudget = false,
    string? Notes = null,
    int? ReceiptId = null);

public record ReapplyPendingExpenseRulesResponse(int UpdatedCount);
