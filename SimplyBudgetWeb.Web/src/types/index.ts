// All amounts are cents (divide by 100 for display); spending averages may include fractional cents.

export interface BudgetCategoryDto {
  id: number
  name: string | null
  description: string | null
  categoryName: string | null
  accountId: number | null
  budgetedAmount: number
  budgetedPercentage: number
  currentBalance: number
  cap: number | null
  isHidden: boolean
  usePercentage: boolean
  monthlyExpenses: number
  monthlyAllocations: number
  threeMonthAverage: number
  sixMonthAverage: number
  twelveMonthAverage: number
}

export interface BudgetResponse {
  totalBudget: number
  totalAccountAmount: number
  estimatedMonthlyIncome: number
  month: string
  categories: BudgetCategoryDto[]
}

export interface ExpenseCategoryDto {
  id: number
  name: string | null
  description: string | null
  categoryName: string | null
  accountId: number | null
  budgetedAmount: number
  budgetedPercentage: number
  currentBalance: number
  cap: number | null
  isHidden: boolean
  usePercentage: boolean
  hasItems: boolean
}

export interface ExpenseCategoryMonthlyExpensePointDto {
  month: string
  amount: number
  budgetedAmount: number
  budgetedPercentage: number
}

export interface ExpenseCategoryMonthlyExpensesDto {
  expenseCategoryId: number
  name: string | null
  budgetedAmount: number
  budgetedPercentage: number
  usePercentage: boolean
  months: ExpenseCategoryMonthlyExpensePointDto[]
}

export interface AccountDto {
  id: number
  name: string | null
  validatedDate: string
  isDefault: boolean
  currentAmount: number
}

export interface AccountBalanceSnapshotDto {
  id: number
  name: string | null
  currentAmount: number
}

export interface HistoryItemDto {
  id: number
  date: string
  description: string | null
  notes: string | null
  isTransfer: boolean
  receipt: ReceiptDto | null
  details: HistoryDetailDto[]
}

export interface HistoryItemUpdateRequest {
  notes: string | null
}

export interface HistoryDetailDto {
  id: number
  expenseCategoryId: number
  categoryName: string | null
  categoryDescription: string | null
  amount: number
  ignoreBudget: boolean
}

export interface RuleDto {
  id: number
  name: string | null
  ruleRegex: string | null
  notes: string | null
  minimumAmount: number | null
  maximumAmount: number | null
  expenseCategoryId: number | null
  categoryName: string | null
}

export interface ExternalLinkRuleDto {
  id: number
  name: string | null
  ruleRegex: string | null
  url: string | null
}

export interface ImportItemDto {
  date: string
  description: string | null
  amount: number
  isDebit: boolean
  suggestedCategoryId: number | null
  suggestedCategoryName: string | null
  isChecked: boolean
  isDuplicate: boolean
}

export interface AssigneeDto {
  id: number
  name: string | null
  email: string | null
}

export interface CurrentUserDto {
  displayName: string
  email: string | null
}

export interface CalculatorTaxOptionDto {
  name: string
  percentage: number
  isDefault: boolean
}

export interface CalculatorTaxOptionsDto {
  options: CalculatorTaxOptionDto[]
}

export interface PendingExpenseDto {
  id: number
  version: string
  date: string
  description: string | null
  amount: number
  isDebit: boolean
  notes: string | null
  assigneeId: number | null
  assigneeName: string | null
  suggestedCategoryId: number | null
  suggestedCategoryName: string | null
  suggestedCategoryDescription: string | null
  hasMatchingReceipt?: boolean
  hasMatchingExpenseNote?: boolean
}

export interface OldestPendingExpenseMonthDto {
  month: string | null
}

export interface PendingExpenseUpdateRequest {
  assigneeId: number | null
  notes: string | null
  version: string
}

export interface ConvertPendingExpenseItemRequest {
  expenseCategoryId: number
  amount: number
}

export interface ConvertPendingExpenseRequest {
  description: string
  date: string
  items: ConvertPendingExpenseItemRequest[]
  version: string
  ignoreBudget: boolean
  notes: string | null
  receiptId: number | null
}

export interface ReceiptLineItemDto {
  id: number
  description: string
  amountCents: number
}

export interface ReceiptImagePoint {
  x: number
  y: number
}

export interface ReceiptImageGeometry {
  version: 1
  corners: [ReceiptImagePoint, ReceiptImagePoint, ReceiptImagePoint, ReceiptImagePoint]
}

export interface ReceiptDto {
  isExpenseNote?: boolean
  imageGeometry?: ReceiptImageGeometry | null
  description: string | null
  id: number
  isLinked: boolean
  merchantName: string | null
  transactionDate: string | null
  totalAmountCents: number | null
  notes: string | null
  processingStatus: string
  processingMessage: string | null
  fileName: string
  uploadedAtUtc: string
  lineItems: ReceiptLineItemDto[]
}

export interface ReceiptUpdateRequest {
  imageGeometry?: ReceiptImageGeometry | null
  updateImageGeometry?: boolean
  description: string | null
  merchantName: string | null
  transactionDate: string | null
  totalAmountCents: number | null
  notes: string | null
  lineItems: Array<{
    description: string
    amountCents: number
  }>
}

export interface TransactionItemRequest {
  expenseCategoryId: number
  amount: number
}

export interface TransactionRequest {
  description: string
  date: string
  items: TransactionItemRequest[]
  notes: string | null
}

export interface TransferRequest {
  description: string
  date: string
  amount: number
  fromCategoryId: number
  toCategoryId: number
}

export interface BudgetDataExportPackageDto {
  formatVersion: number
  exportedAtUtc: string
  source: string | null
  accounts: BudgetDataExportAccountDto[]
  categories: BudgetDataExportCategoryDto[]
  items: BudgetDataExportItemDto[]
  itemDetails: BudgetDataExportItemDetailDto[]
  rules: BudgetDataExportRuleDto[]
  metadata: BudgetDataExportMetadataDto[]
}

export interface BudgetDataExportAccountDto {
  id: number
  name: string | null
  validatedDate: string
  isDefault: boolean
}

export interface BudgetDataExportCategoryDto {
  id: number
  name: string | null
  description: string | null
  categoryName: string | null
  accountId: number | null
  budgetedAmount: number
  budgetedPercentage: number
  currentBalance: number
  cap: number | null
  isHidden: boolean
}

export interface BudgetDataExportItemDto {
  id: number
  date: string
  description: string | null
  notes: string | null
}

export interface BudgetDataExportItemDetailDto {
  id: number
  expenseCategoryItemId: number
  expenseCategoryId: number
  amount: number
  ignoreBudget: boolean
}

export interface BudgetDataExportRuleDto {
  id: number
  name: string | null
  ruleRegex: string | null
  expenseCategoryId: number | null
  notes: string | null
  minimumAmount: number | null
  maximumAmount: number | null
}

export interface BudgetDataExportMetadataDto {
  id: number
  key: string | null
  value: string | null
}
