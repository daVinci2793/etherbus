namespace EtherBus.Core;

/// <summary>
/// Pure functional result type for explicit error handling without exception-driven control flow.
/// </summary>
public readonly record struct Result<T>
{
    public bool IsSuccess { get; }
    public T? Value { get; }
    public string ErrorCode { get; }
    public string ErrorMessage { get; }

    private Result(bool isSuccess, T? value, string errorCode, string errorMessage)
    {
        IsSuccess = isSuccess;
        Value = value;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
    }

    public static Result<T> Ok(T value) => new(true, value, string.Empty, string.Empty);

    public static Result<T> Fail(string errorCode, string errorMessage) =>
        new(false, default, string.IsNullOrWhiteSpace(errorCode) ? "ERR_UNKNOWN" : errorCode, errorMessage ?? string.Empty);

    public Result<TOut> Map<TOut>(Func<T, TOut> mapper) =>
        IsSuccess ? Result<TOut>.Ok(mapper(Value!)) : Result<TOut>.Fail(ErrorCode, ErrorMessage);

    public Result<TOut> Bind<TOut>(Func<T, Result<TOut>> binder) =>
        IsSuccess ? binder(Value!) : Result<TOut>.Fail(ErrorCode, ErrorMessage);

    public TResult Match<TResult>(Func<T, TResult> onSuccess, Func<string, string, TResult> onFailure) =>
        IsSuccess ? onSuccess(Value!) : onFailure(ErrorCode, ErrorMessage);
}
