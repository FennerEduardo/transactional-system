namespace transactionalsystem.Domain.Kernel;

public sealed class DomainValidationException : Exception
{
    public DomainValidationException(string message) : base(message) { }

    /// <summary>The fields that broke a rule of the feature (field, rule, message), when the error is about the payload.</summary>
    public IReadOnlyList<object>? Errors { get; init; }
}
