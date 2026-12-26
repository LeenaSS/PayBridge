namespace PayBridge.Domain.Payments;

public enum PaymentStatus
{
    /// <summary>Accepted by the API, waiting for the processing service.</summary>
    Pending,
    /// <summary>Fraud check / provider submission in progress or awaiting provider callback.</summary>
    Processing,
    /// <summary>Provider confirmed the charge.</summary>
    Completed,
    /// <summary>Rejected by fraud, declined by provider or failed permanently.</summary>
    Failed,
    /// <summary>Cancelled by the merchant before processing started.</summary>
    Cancelled
}
