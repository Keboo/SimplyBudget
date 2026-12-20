namespace SimplyBudgetWeb.Services;

public static class ReceiptMatchWindow
{
    public const int Days = 5;

    public static DateTime Start(DateTime date) => date.Date.AddDays(-Days);

    public static DateTime End(DateTime date) => date.Date.AddDays(Days);

    public static bool IsMatch(DateTime? transactionDate, int? totalAmountCents, DateTime expenseDate, int expenseAmountCents)
        => totalAmountCents == expenseAmountCents &&
           transactionDate >= Start(expenseDate) &&
           transactionDate <= End(expenseDate);

    public static DateTime[] AffectedMonths(DateTime? transactionDate)
        => transactionDate is { } date
            ? [Start(date), date.Date, End(date)]
            : [];
}
