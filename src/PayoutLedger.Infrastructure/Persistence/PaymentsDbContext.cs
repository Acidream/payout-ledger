using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Infrastructure.Persistence;

public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Merchant> Merchants => Set<Merchant>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Payout> Payouts => Set<Payout>();
    public DbSet<Chargeback> Chargebacks => Set<Chargeback>();
    public DbSet<Adjustment> Adjustments => Set<Adjustment>();
    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();
    public DbSet<AccountBalance> AccountBalances => Set<AccountBalance>();
    public DbSet<OutboxInstruction> OutboxInstructions => Set<OutboxInstruction>();
    public DbSet<StripeEventIssue> StripeEventIssues => Set<StripeEventIssue>();
    public DbSet<StripeEventCursor> StripeEventCursors => Set<StripeEventCursor>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Account>().HaveConversion<AccountConverter>().HaveMaxLength(200);
        configurationBuilder.Properties<ExternalId>().HaveConversion<ExternalIdConverter>().HaveMaxLength(ExternalId.MaxLength)
            .UseCollation(IdCollation);
        // Money is exact: the domain refuses amounts with more places than the column keeps.
        configurationBuilder.Properties<decimal>().HavePrecision(19, Money.Places);
    }

    /// <summary>
    /// For columns that hold ids from outside: compares them character by character, as Stripe and the
    /// code do. SQL Server's usual collations take pi_aB and pi_Ab for the same id.
    /// </summary>
    private const string IdCollation = "Latin1_General_100_BIN2";

    /// <summary>
    /// Shadow <c>rowversion</c> column on the rows that are read without a lock. SQL Server changes
    /// it on every update, and EF Core adds <c>WHERE Version = @read</c> to each UPDATE, so saving a
    /// row someone else changed since it was read updates nothing and throws
    /// <see cref="DbUpdateConcurrencyException"/>. The domain classes do not know about it.
    /// </summary>
    internal const string VersionColumn = "Version";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Merchant>(merchant =>
        {
            HasIds(merchant, "MerchantIds");
            merchant.Property<byte[]>(VersionColumn).IsRowVersion();
        });

        modelBuilder.Entity<Payment>(payment =>
        {
            HasIds(payment, "PaymentIds");
            payment.Ignore(p => p.Net);
            payment.Property<byte[]>(VersionColumn).IsRowVersion();
            payment.HasOne<Merchant>().WithMany().HasForeignKey(p => p.MerchantId).OnDelete(DeleteBehavior.NoAction);
            payment.HasIndex(p => new { p.Settled, p.SettlesOn }); // the settle job's query
        });

        modelBuilder.Entity<Payout>(payout =>
        {
            HasIds(payout, "PayoutIds");
            payout.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
            payout.Property<byte[]>(VersionColumn).IsRowVersion();
            payout.HasOne<Merchant>().WithMany().HasForeignKey(p => p.MerchantId).OnDelete(DeleteBehavior.NoAction);
            payout.HasIndex(p => new { p.Status, p.CreatedAt }); // reconciliation's stuck payouts
        });

        modelBuilder.Entity<Chargeback>(chargeback =>
        {
            HasIds(chargeback, "ChargebackIds");
            chargeback.Property(c => c.Status).HasConversion<string>().HasMaxLength(20);
            chargeback.Property<byte[]>(VersionColumn).IsRowVersion();
            chargeback.HasOne<Payment>().WithMany().HasForeignKey(c => c.PaymentId);
            chargeback.HasOne<Merchant>().WithMany().HasForeignKey(c => c.MerchantId).OnDelete(DeleteBehavior.NoAction);
        });

        // No version: an adjustment is never changed.
        modelBuilder.Entity<Adjustment>(adjustment =>
        {
            HasIds(adjustment, "AdjustmentIds");
            adjustment.Property(a => a.Reason).HasMaxLength(Adjustment.MaxReasonLength);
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
            // NULL, NULL, NULL) unique. EF Core would otherwise filter out every row with a NULL.
            entry.HasIndex(e => new { e.OperationType, e.PaymentId, e.PayoutId, e.ChargebackId, e.AdjustmentId }).IsUnique()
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
            entry.HasOne<Adjustment>().WithMany().HasForeignKey(e => e.AdjustmentId).OnDelete(DeleteBehavior.NoAction);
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

        modelBuilder.Entity<OutboxInstruction>(outbox =>
        {
            outbox.ToTable("Outbox");
            outbox.Property(o => o.Kind).HasConversion<string>().HasMaxLength(20);
            outbox.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
            outbox.Property(o => o.PayoutId).HasMaxLength(ExternalId.MaxLength).UseCollation(IdCollation);
            outbox.Property(o => o.MerchantId).HasMaxLength(ExternalId.MaxLength).UseCollation(IdCollation);
            outbox.HasIndex(o => new { o.Kind, o.PayoutId }).IsUnique();
            outbox.HasIndex(o => new { o.Status, o.NextAttemptAt }); // the worker's query
        });

        modelBuilder.Entity<StripeEventIssue>(issue =>
        {
            issue.Property(i => i.EventId).HasMaxLength(255).UseCollation(IdCollation);
            issue.HasIndex(i => i.EventId).IsUnique();
            issue.Property(i => i.Type).HasMaxLength(100);
            issue.Property(i => i.Account).HasMaxLength(ExternalId.MaxLength).UseCollation(IdCollation);
        });

        modelBuilder.Entity<StripeEventCursor>(cursor =>
        {
            cursor.HasKey(c => c.Account);
            cursor.Property(c => c.Account).HasMaxLength(ExternalId.MaxLength).UseCollation(IdCollation);
        });
    }

    /// <summary>
    /// Which of PaymentId, PayoutId, ChargebackId and AdjustmentId each operation sets, the others staying null:
    /// written from <see cref="EntrySource.RowsNamedBy"/>, one clause per set of rows.
    /// </summary>
    private static readonly string EntrySourceCheck = string.Join(" OR ",
        Enum.GetValues<OperationType>().GroupBy(EntrySource.RowsNamedBy).Select(g => OperationIdsClause(g, g.Key)));

    private static string OperationIdsClause(IEnumerable<OperationType> operations, SourceRows named) =>
        $"([OperationTypeId] IN ({string.Join(", ", operations.Select(t => (int)t))})"
        + $" AND [PaymentId] IS {(named.HasFlag(SourceRows.Payment) ? "NOT " : "")}NULL"
        + $" AND [PayoutId] IS {(named.HasFlag(SourceRows.Payout) ? "NOT " : "")}NULL"
        + $" AND [ChargebackId] IS {(named.HasFlag(SourceRows.Chargeback) ? "NOT " : "")}NULL"
        + $" AND [AdjustmentId] IS {(named.HasFlag(SourceRows.Adjustment) ? "NOT " : "")}NULL)";

    /// <summary>
    /// A numeric primary key from a HiLo sequence, so EF Core assigns it on Add, before the save,
    /// and the journal entry of the same unit can name the row. Plus the outside id, unique.
    /// </summary>
    private static void HasIds<T>(EntityTypeBuilder<T> row, string sequence) where T : ExternallyIdentified
    {
        row.HasKey(r => r.Id);
        row.Property(r => r.Id).UseHiLo(sequence);
        row.HasIndex(r => r.ExternalId).IsUnique();
    }

    private sealed class AccountConverter() : ValueConverter<Account, string>(a => a.Code, code => new Account(code));
    private sealed class ExternalIdConverter() : ValueConverter<ExternalId, string>(id => id.Value, value => new ExternalId(value));

}
