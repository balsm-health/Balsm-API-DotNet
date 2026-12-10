using Balsm.Auth.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Balsm.Auth.Infrastructure.Configuration;

public sealed class SocialLinkTicketConfiguration : IEntityTypeConfiguration<SocialLinkTicket>
{
    public void Configure(EntityTypeBuilder<SocialLinkTicket> builder)
    {
        builder.ToTable("social_link_ticket");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.TokenHash).HasColumnName("token_hash").IsRequired();
        builder.Property(x => x.Provider).HasColumnName("provider").IsRequired();
        builder.Property(x => x.ProviderSubject).HasColumnName("provider_subject").IsRequired();
        builder.Property(x => x.ProviderEmail).HasColumnName("provider_email");
        builder.Property(x => x.ProviderEmailVerified).HasColumnName("provider_email_verified").IsRequired();
        builder.Property(x => x.CountryCode).HasColumnName("country_code").IsRequired();
        builder.Property(x => x.GivenName).HasColumnName("given_name");
        builder.Property(x => x.FamilyName).HasColumnName("family_name");
        builder.Property(x => x.AppleRefreshTokenCiphertext).HasColumnName("apple_refresh_token_ciphertext");
        builder.Property(x => x.HiddenEmail).HasColumnName("hidden_email").IsRequired();
        builder.Property(x => x.TargetUserId).HasColumnName("target_user_id");
        builder.Property(x => x.TargetEmail).HasColumnName("target_email");
        builder.Property(x => x.Language).HasColumnName("language");
        builder.Property(x => x.CodeHash).HasColumnName("code_hash");
        builder.Property(x => x.CodeSentAt).HasColumnName("code_sent_at");
        builder.Property(x => x.CodesSent).HasColumnName("codes_sent").IsRequired();
        builder.Property(x => x.Attempts).HasColumnName("attempts").IsRequired();
        builder.Property(x => x.LastAttemptAt).HasColumnName("last_attempt_at");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at").IsRequired();
        builder.Property(x => x.ConsumedAt).HasColumnName("consumed_at");

        // Every request finds its ticket by the token's hash.
        builder.HasIndex(x => x.TokenHash).IsUnique();

        // The link pause sums recent tries across an account's tickets.
        builder.HasIndex(x => new { x.TargetUserId, x.LastAttemptAt });

        // Expired tickets are swept by age.
        builder.HasIndex(x => x.ExpiresAt);
    }
}
