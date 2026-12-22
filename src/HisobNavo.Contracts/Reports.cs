namespace HisobNavo.Contracts.Reports;

public sealed record DashboardDto(
    DateOnly Date,
    decimal SalesTotal,
    int SalesCount,
    decimal DebtIssuedToday,
    decimal RepaymentsToday,
    decimal TotalReceivables,
    decimal TotalAdvances,
    int DebtorsCount,
    decimal CashToday,
    decimal NonCashGrossToday,
    decimal NonCashNetToday,
    decimal DeductionsToday,
    decimal ExpensesToday,
    int LowStockCount,
    int ExpiringSoonCount,
    int DeadNotifications,
    IReadOnlyList<TopDebtorDto> TopDebtors);

public sealed record TopDebtorDto(Guid CustomerId, string Name, decimal Balance, int? DebtDays);

public sealed record DebtAgingDto(decimal Total, decimal Days0To7, decimal Days8To30, decimal Days31To90, decimal Over90, IReadOnlyList<TopDebtorDto> Debtors);

public sealed record PnlDto(
    DateOnly From,
    DateOnly To,
    decimal Revenue,
    decimal Returns,
    decimal NetRevenue,
    decimal? CostOfGoods,
    decimal? GrossProfit,
    bool CostReliable,
    decimal UnreliableRevenue,
    decimal Deductions,
    decimal Expenses,
    IReadOnlyList<ExpenseLineDto> ExpensesByCategory,
    decimal WriteOffs,
    decimal? NetProfit,
    string Formula);

public sealed record ExpenseLineDto(Guid? CategoryId, string Name, decimal Amount);

public sealed record AbcItemDto(Guid ProductId, string ProductName, decimal Revenue, decimal Quantity, decimal Share, decimal CumulativeShare, string Class);

public sealed record HourlyDto(int Hour, decimal Total, int Count);

public sealed record StaffKpiDto(Guid UserId, string Name, int SalesCount, decimal SalesTotal, decimal AverageCheck, decimal Returns, decimal Discounts, int Reversals, decimal ShiftDiscrepancy);

public sealed record CashAccountReportDto(Guid AccountId, string Name, string Kind, decimal Opening, decimal Inflow, decimal Outflow, decimal Closing);

public sealed record PaymentMethodReportDto(Guid? PaymentMethodId, string Name, decimal Gross, decimal Deduction, decimal Net, int Count);

public sealed record DailyPointDto(DateOnly Date, decimal Sales, decimal Repayments, decimal DebtIssued, decimal Expenses);

public sealed record ReconciliationResultDto(int CustomersChecked, int Mismatches, int SuppliersChecked, int SupplierMismatches, DateTimeOffset CheckedAt);
