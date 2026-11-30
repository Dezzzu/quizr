using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Quizr.Domain.Entities;

namespace Quizr.App.Data.Configurations;

internal sealed class TapConfirmationConfiguration : IEntityTypeConfiguration<TapConfirmation>
{
    public void Configure(EntityTypeBuilder<TapConfirmation> builder)
    {
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedOnAdd();

        builder.Property(t => t.PlayerId).HasConversion(IdConverters.Player);
        builder.HasOne<Player>().WithMany().HasForeignKey(t => t.PlayerId);

        builder.Property(t => t.GameId).HasConversion(IdConverters.Game);
        builder.HasOne<Game>().WithMany().HasForeignKey(t => t.GameId);

        // What TapConfirmationService's upsert conflicts on: one armed tap per person, game
        // and action, so two quick taps arm it once rather than racing to insert twice.
        builder
            .HasIndex(t => new
            {
                t.PlayerId,
                t.GameId,
                t.Action,
            })
            .IsUnique();
    }
}
