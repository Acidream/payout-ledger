using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Infrastructure.Persistence;

public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Payout> Payouts => Set<Payout>();
    public DbSet<Chargeback> Chargebacks => Set<Chargeback>();
    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();
    public DbSet<AccountBalance> AccountBalances => Set<AccountBalance>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Account>().HaveConversion<AccountConverter>().HaveMaxLength(200);
        // Money is exact: decimal(19,4) keeps every cent (and sub-cent inputs) without rounding.
        configurationBuilder.Properties<decimal>().HavePrecision(19, 4);
    }

    /// <summary>
    /// Shadow <c>rowversion</c> column on the rows that are read without a lock. SQL Server changes
    /// it on every update, and EF Core adds <c>WHERE Version = @read</c> to each UPDATE, so saving a
    /// row someone else changed since it was read updates nothing and throws
    /// <see cref="DbUpdateConcurrencyException"/>. The domain classes do not know about it.
    /// </summary>
    internal const string VersionColumn = "Version";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Payment>(payment =>
        {
            payment.HasKey(p => p.Id);
            payment.Property(p => p.MerchantId).IsRequired();
            payment.Ignore(p => p.Net);
            payment.Property<byte[]>(VersionColumn).IsRowVersion();
        });

        modelBuilder.Entity<Payout>(payout =>
        {
            payout.HasKey(p => p.Id);
            payout.Property(p => p.Status).HasConversion<string>();
            payout.Property<byte[]>(VersionColumn).IsRowVersion();
        });

        modelBuilder.Entity<Chargeback>(chargeback =>
        {
            chargeback.HasKey(c => c.Id);
            chargeback.Property(c => c.Status).HasConversion<string>();
            chargeback.Property<byte[]>(VersionColumn).IsRowVersion();
            chargeback.HasOne<Payment>().WithMany().HasForeignKey(c => c.PaymentId);
        });

        modelBuilder.Entity<JournalEntry>(entry =>
        {
            entry.HasKey(e => e.Sequence);
            entry.Property(e => e.Sequence).ValueGeneratedOnAdd();
            // The database, not only the code, refuses a second entry with the same key.
            entry.HasIndex(e => e.IdempotencyKey).IsUnique();
            entry.OwnsMany(e => e.Postings, posting =>
            {
                posting.ToTable("Postings");
                posting.WithOwner().HasForeignKey("JournalEntrySequence");
                posting.HasKey("JournalEntrySequence", nameof(Posting.Line));
                posting.Property(p => p.Line).ValueGeneratedNever();
                posting.HasIndex(p => p.Account);
            });
            entry.Navigation(e => e.Postings).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        // No version: balance rows are only changed after LockBalanceAsync has locked them.
        modelBuilder.Entity<AccountBalance>(balance =>
        {
            balance.HasKey(b => b.Account);
        });
    }

    private sealed class AccountConverter() : ValueConverter<Account, string>(a => a.Code, code => new Account(code));
}
