using Runwick.Samples.Workflows;

namespace Runwick.Docs.Snippets;

// The small services the examples call. They stand in for your own code.
public interface IEmails
{
    Task SendAsync(Guid orderId, string template, CancellationToken cancellationToken);
}

public interface IPricing
{
    Task<decimal> QuoteAsync(Guid orderId);
}

public sealed record ShipResponse(bool OutOfStock, bool RateLimited, TimeSpan RetryAfter, string ParcelId);

public interface IShippingApi
{
    Task<ShipResponse> ShipAsync(Guid orderId, string idempotencyKey, CancellationToken cancellationToken);
}

public interface IInventory
{
    Task ReserveAsync(Guid orderId, string idempotencyKey, CancellationToken cancellationToken);

    Task ReleaseAsync(Guid orderId, string idempotencyKey, CancellationToken cancellationToken);
}

public sealed record Delivered(string Signature);

public sealed record Cancelled(string Reason);

public sealed record PaymentSettled(string Reference);

public sealed record Comment(string Text);
