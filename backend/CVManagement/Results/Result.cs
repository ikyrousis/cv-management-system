namespace CVManagement.Results;

public enum FailureKind
{
    NotFound,
    Validation,
    Unauthorized,

    /// Refused only because a parallel request with the same credential got there first. Answered as
    /// Unauthorized, but the credential the other request was given is good and must be left alone.
    Overtaken,

    /// Refused for lack of capacity; nothing was accepted, and trying again later can succeed.
    Unavailable
}

public sealed record ServiceFailure(FailureKind Kind, string Message)
{
    public static ServiceFailure NotFound(string message) => new(FailureKind.NotFound, message);

    public static ServiceFailure Validation(string message) => new(FailureKind.Validation, message);

    public static ServiceFailure Unauthorized(string message) => new(FailureKind.Unauthorized, message);

    public static ServiceFailure Overtaken(string message) => new(FailureKind.Overtaken, message);

    public static ServiceFailure Unavailable(string message) => new(FailureKind.Unavailable, message);
}

public sealed class Result
{
    private readonly ServiceFailure? _failure;

    private Result(ServiceFailure? failure) => _failure = failure;

    public bool IsSuccess => _failure is null;

    public ServiceFailure Failure =>
        _failure ?? throw new InvalidOperationException("A successful result carries no failure.");

    public static Result Success() => new(null);

    public static Result Fail(ServiceFailure failure) => new(failure);
}

public sealed class Result<T>
{
    private readonly ServiceFailure? _failure;

    private Result(T? value, ServiceFailure? failure)
    {
        Value = value;
        _failure = failure;
    }

    public bool IsSuccess => _failure is null;

    public T? Value { get; }

    public ServiceFailure Failure =>
        _failure ?? throw new InvalidOperationException("A successful result carries no failure.");

    public static Result<T> Ok(T value) => new(value, null);

    public static Result<T> Fail(ServiceFailure failure) => new(default, failure);
}
