namespace AiReceptionist.Api.Domain;

/// <summary>Which date a customer list's date range is applied to.</summary>
public enum CustomerDateField
{
    /// <summary>The customer's most recent completed visit.</summary>
    LastVisit,

    /// <summary>When the customer was first recorded.</summary>
    Added,
}
