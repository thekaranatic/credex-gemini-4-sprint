using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Credex.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Credex.Api.Data;

[Table("borrowers")]
public class BorrowerEntity
{
    [Key]
    [Column("id")]
    [MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    [Required]
    [Column("borrower_name")]
    [MaxLength(200)]
    public string BorrowerName { get; set; } = string.Empty;

    [Required]
    [Column("sector")]
    [MaxLength(120)]
    public string Sector { get; set; } = string.Empty;

    [Column("monthly_cash_inflow")]
    public decimal MonthlyCashInflow { get; set; }

    [Column("monthly_debt_obligation")]
    public decimal MonthlyDebtObligation { get; set; }

    [Column("overdue_receivables_ratio")]
    public decimal OverdueReceivablesRatio { get; set; }

    [Column("drawn_balance")]
    public decimal DrawnBalance { get; set; }

    [Column("undrawn_credit_limit")]
    public decimal UndrawnCreditLimit { get; set; }

    [Column("collateral_value")]
    public decimal CollateralValue { get; set; }

    [Required]
    [Column("collateral_type")]
    [MaxLength(40)]
    public string CollateralType { get; set; } = "Machinery";

    [Column("created_at_utc")]
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    [Column("updated_at_utc")]
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public ExtractedBorrowerSignals ToSignals() => new(
        BorrowerName: BorrowerName,
        Sector: Sector,
        MonthlyCashInflow: MonthlyCashInflow,
        MonthlyDebtObligation: MonthlyDebtObligation,
        OverdueReceivablesRatio: OverdueReceivablesRatio,
        DrawnBalance: DrawnBalance,
        UndrawnCreditLimit: UndrawnCreditLimit,
        CollateralValue: CollateralValue,
        CollateralType: CollateralType
    );

    public static BorrowerEntity FromSignals(string id, ExtractedBorrowerSignals s) => new()
    {
        Id = id,
        BorrowerName = s.BorrowerName,
        Sector = s.Sector,
        MonthlyCashInflow = s.MonthlyCashInflow,
        MonthlyDebtObligation = s.MonthlyDebtObligation,
        OverdueReceivablesRatio = s.OverdueReceivablesRatio,
        DrawnBalance = s.DrawnBalance,
        UndrawnCreditLimit = s.UndrawnCreditLimit,
        CollateralValue = s.CollateralValue,
        CollateralType = s.CollateralType,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow
    };
}

public class CredexDbContext(DbContextOptions<CredexDbContext> options) : DbContext(options)
{
    public DbSet<BorrowerEntity> Borrowers => Set<BorrowerEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BorrowerEntity>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Sector);
            entity.Property(e => e.MonthlyCashInflow).HasPrecision(18, 2);
            entity.Property(e => e.MonthlyDebtObligation).HasPrecision(18, 2);
            entity.Property(e => e.OverdueReceivablesRatio).HasPrecision(6, 4);
            entity.Property(e => e.DrawnBalance).HasPrecision(18, 2);
            entity.Property(e => e.UndrawnCreditLimit).HasPrecision(18, 2);
            entity.Property(e => e.CollateralValue).HasPrecision(18, 2);
        });
    }
}
