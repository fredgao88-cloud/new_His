namespace NewHis.SharedKernel.Exceptions;

public static class ErrorCodes
{
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string ForbiddenScope = "FORBIDDEN_SCOPE";
    public const string ConcurrencyConflict = "CONCURRENCY_CONFLICT";
    public const string IdempotencyConflict = "IDEMPOTENCY_CONFLICT";
    public const string IdempotencyInProgress = "IDEMPOTENCY_IN_PROGRESS";
    public const string BedAlreadyOccupied = "BED_ALREADY_OCCUPIED";
    public const string RegCannotCancelAfterConsult = "REG_CANNOT_CANCEL_AFTER_CONSULT";
    public const string AdmissionNotInWard = "ADMISSION_NOT_IN_WARD";
    public const string OrderInvalidTransition = "ORDER_INVALID_TRANSITION";
    public const string OrderGroupIncomplete = "ORDER_GROUP_INCOMPLETE";
    public const string YbPartialRefundRequiresResettle = "YB_PARTIAL_REFUND_REQUIRES_RESETTLE";
    public const string StockInsufficient = "STOCK_INSUFFICIENT";
    public const string DepositInsufficient = "DEPOSIT_INSUFFICIENT";
    public const string ReconcileBlockedByPendingTx = "RECONCILE_BLOCKED_BY_PENDING_TX";
    public const string YbGatewayError = "YB_GATEWAY_ERROR";
    public const string LisSourceUnavailable = "LIS_SOURCE_UNAVAILABLE";
    public const string YbTimeoutUnknown = "YB_TIMEOUT_UNKNOWN";
    public const string YbResettleIncomplete = "YB_RESETTLE_INCOMPLETE";
    public const string NotFound = "NOT_FOUND";
}

public sealed class BusinessException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public string Title { get; }

    public BusinessException(string code, string title, string detail, int statusCode = 422)
        : base(detail)
    {
        Code = code;
        Title = title;
        StatusCode = statusCode;
    }
}
