namespace Acme.Shared.Contracts;

public abstract record IntegrationEvent;

public sealed record PaymentCreated(Guid PaymentId, decimal Amount) : IntegrationEvent;
