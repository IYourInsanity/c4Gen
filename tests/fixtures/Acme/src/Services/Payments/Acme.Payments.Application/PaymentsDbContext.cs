using Microsoft.EntityFrameworkCore;

namespace Acme.Payments.Application;

public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options);
