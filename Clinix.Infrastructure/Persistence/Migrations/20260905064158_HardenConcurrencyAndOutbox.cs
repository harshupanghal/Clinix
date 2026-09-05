using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Clinix.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HardenConcurrencyAndOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxMessages_Processed_OccurredAtUtc",
                table: "OutboxMessages");

            migrationBuilder.AlterColumn<string>(
                name: "Channel",
                table: "OutboxMessages",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeadLetteredAtUtc",
                table: "OutboxMessages",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastError",
                table: "OutboxMessages",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LockedBy",
                table: "OutboxMessages",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LockedUntilUtc",
                table: "OutboxMessages",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NextAttemptAtUtc",
                table: "OutboxMessages",
                type: "datetime2",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<byte[]>(
                name: "RowVersion",
                table: "InventoryItems",
                type: "rowversion",
                rowVersion: true,
                nullable: false,
                defaultValue: new byte[0]);

            migrationBuilder.AddColumn<byte[]>(
                name: "RowVersion",
                table: "FollowUps",
                type: "rowversion",
                rowVersion: true,
                nullable: false,
                defaultValue: new byte[0]);

            migrationBuilder.AddColumn<byte[]>(
                name: "RowVersion",
                table: "Appointments",
                type: "rowversion",
                rowVersion: true,
                nullable: false,
                defaultValue: new byte[0]);

            migrationBuilder.CreateIndex(
                name: "IX_Users_Email",
                table: "Users",
                column: "Email",
                unique: true,
                filter: "[IsDeleted] = 0 AND [Email] IS NOT NULL AND [Email] <> ''");

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_Claim",
                table: "OutboxMessages",
                columns: new[] { "Processed", "NextAttemptAtUtc", "LockedUntilUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_DeadLettered",
                table: "OutboxMessages",
                column: "DeadLetteredAtUtc",
                filter: "[DeadLetteredAtUtc] IS NOT NULL");

            // Backfill: existing unprocessed messages become immediately due
            // rather than sitting at DateTime.MinValue.
            migrationBuilder.Sql(@"
                UPDATE [OutboxMessages]
                SET [NextAttemptAtUtc] = [OccurredAtUtc]
                WHERE [NextAttemptAtUtc] = '0001-01-01';");

            // Storage-level backstop against double-booking.
            //
            // The application already serialises booking with a UPDLOCK/HOLDLOCK
            // range lock, but that only protects callers who go through
            // AppointmentAppService. This index makes an exact duplicate slot
            // impossible for ANY writer. It is filtered to the slot-blocking
            // statuses (Pending=0, Confirmed=1, Scheduled=2, Rescheduled=5) so a
            // cancelled or completed appointment frees the slot for rebooking.
            //
            // Note: this catches identical start times, not partial overlaps.
            // Full overlap exclusion needs a range type with a GiST exclusion
            // constraint, which SQL Server has no equivalent for - hence the
            // application-level range lock remains the primary guarantee.
            migrationBuilder.Sql(@"
                IF EXISTS (
                    SELECT 1 FROM [Appointments]
                    WHERE [Status] IN (0, 1, 2, 5)
                    GROUP BY [ProviderId], [Start]
                    HAVING COUNT(*) > 1)
                BEGIN
                    RAISERROR (
                        'Cannot create UX_Appointments_Provider_Start_Active: the Appointments table already contains double-booked slots. Resolve the duplicates (cancel or reschedule one of each pair) and re-run this migration.',
                        16, 1);
                END;

                CREATE UNIQUE INDEX [UX_Appointments_Provider_Start_Active]
                ON [Appointments] ([ProviderId], [Start])
                WHERE [Status] IN (0, 1, 2, 5);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS [UX_Appointments_Provider_Start_Active] ON [Appointments];");

            migrationBuilder.DropIndex(
                name: "IX_Users_Email",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_OutboxMessages_Claim",
                table: "OutboxMessages");

            migrationBuilder.DropIndex(
                name: "IX_OutboxMessages_DeadLettered",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "DeadLetteredAtUtc",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "LastError",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "LockedBy",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "LockedUntilUtc",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "NextAttemptAtUtc",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "InventoryItems");

            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "FollowUps");

            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "Appointments");

            migrationBuilder.AlterColumn<string>(
                name: "Channel",
                table: "OutboxMessages",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(50)",
                oldMaxLength: 50,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_Processed_OccurredAtUtc",
                table: "OutboxMessages",
                columns: new[] { "Processed", "OccurredAtUtc" });
        }
    }
}
