using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using PayoutLedger.Domain;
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
            HasIds(payment, "PaymentIds");
            payment.Property(p => p.MerchantId).IsRequired();
            payment.Ignore(p => p.Net);
            payment.Property<byte[]>(VersionColumn).IsRowVersion();
        });

        modelBuilder.Entity<Payout>(payout =>
        {
            HasIds(payout, "PayoutIds");
            payout.Property(p => p.Status).HasConversion<string>();
            payout.Property<byte[]>(VersionColumn).IsRowVersion();
        });

        modelBuilder.Entity<Chargeback>(chargeback =>
        {
            HasIds(chargeback, "ChargebackIds");
            chargeback.Property(c => c.Status).HasConversion<string>();
            chargeback.Property<byte[]>(VersionColumn).IsRowVersion();
            chargeback.HasOne<Payment>().WithMany().HasForeignKey(c => c.PaymentId);
        });

        modelBuilder.Entity<JournalEntry>(entry =>
        {
            entry.HasKey(e => e.Sequence);
            // An identity, not a HiLo sequence like the other ids: it must follow commit order.
            entry.Property(e => e.Sequence).UseIdentityColumn();
            entry.Property(e => e.OperationType).HasColumnName("OperationTypeId");
            entry.HasOne<OperationTypeRow>().WithMany().HasForeignKey(e => e.OperationType)
                .OnDelete(DeleteBehavior.NoAction);

            // Each operation is posted once per row: the database, not only the code, refuses a
            // second entry, so a retried webhook or job cannot post twice. Unfiltered on purpose:
            // a SQL Server unique index counts NULLs as equal, which is what makes (Capture, 5,
            // NULL, NULL) unique. EF Core would otherwise filter out every row with a NULL.
            entry.HasIndex(e => new { e.OperationType, e.PaymentId, e.PayoutId, e.ChargebackId }).IsUnique()
                .HasFilter(null)
                .HasDatabaseName("UX_JournalEntries_Source");
            // Each operation names exactly the rows it is for; without this, an entry missing its id
            // would slip past the index above.
            entry.ToTable(table => table.HasCheckConstraint("CK_JournalEntries_Source", EntrySourceCheck));
            // Real foreign keys, so an entry cannot name a row that does not exist and EF Core
            // inserts the row before its entry. No cascade: the ledger is never deleted from.
            entry.HasOne<Payment>().WithMany().HasForeignKey(e => e.PaymentId).OnDelete(DeleteBehavior.NoAction);
            entry.HasOne<Payout>().WithMany().HasForeignKey(e => e.PayoutId).OnDelete(DeleteBehavior.NoAction);
            entry.HasOne<Chargeback>().WithMany().HasForeignKey(e => e.ChargebackId).OnDelete(DeleteBehavior.NoAction);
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

        modelBuilder.Entity<OperationTypeRow>(type =>
        {
            type.ToTable("OperationTypes");
            type.HasKey(t => t.Id);
            type.Property(t => t.Id).ValueGeneratedNever();
            type.Property(t => t.Name).HasMaxLength(20);
            type.HasIndex(t => t.Name).IsUnique();
            type.HasData(Enum.GetValues<OperationType>().Select(t => new OperationTypeRow { Id = t, Name = t.ToString() }));
        });

        // No version: balance rows are only changed after LockBalanceAsync has locked them.
        modelBuilder.Entity<AccountBalance>(balance =>
        {
            balance.HasKey(b => b.Account);
        });
    }

    /// <summary>Which of PaymentId, PayoutId and ChargebackId each operation sets; the others stay null.</summary>
    private static readonly string EntrySourceCheck = string.Join(" OR ",
        Sets([OperationType.Capture, OperationType.Settle], payment: true),
        Sets([OperationType.Payout, OperationType.PayoutPaid, OperationType.PayoutFailed], payout: true),
        Sets([OperationType.ChargebackOpened, OperationType.ChargebackWon], payment: true, chargeback: true));

    private static string Sets(OperationType[] types, bool payment = false, bool payout = false, bool chargeback = false) =>
        $"([OperationTypeId] IN ({string.Join(", ", types.Select(t => (int)t))})"
        + $" AND [PaymentId] IS {(payment ? "NOT " : "")}NULL"
        + $" AND [PayoutId] IS {(payout ? "NOT " : "")}NULL"
        + $" AND [ChargebackId] IS {(chargeback ? "NOT " : "")}NULL)";

    /// <summary>
    /// A numeric primary key from a HiLo sequence, so EF Core assigns it on Add, before the save,
    /// and the journal entry of the same unit can name the row. Plus the outside id, unique.
    /// </summary>
    private static void HasIds<T>(EntityTypeBuilder<T> row, string sequence) where T : class
    {
        row.HasKey("Id");
        row.Property<long>("Id").UseHiLo(sequence);
        row.Property<string>(nameof(Payment.ExternalId)).HasMaxLength(ExternalId.MaxLength);
        row.HasIndex(nameof(Payment.ExternalId)).IsUnique();
    }

    private sealed class AccountConverter() : ValueConverter<Account, string>(a => a.Code, code => new Account(code));
}
