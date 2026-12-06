namespace Paysys.BLL.Exceptions;

// An idempotency key that already belongs to a transaction was sent again with a different
// amount or destination. Answering with the stored result would tell the client its new
// request succeeded, so the request is refused instead.
public class IdempotencyKeyReusedException : Exception
{
    public IdempotencyKeyReusedException()
        : base("This idempotency key was already used for a different payment. Use a new key for a new payment.")
    {
    }
}
