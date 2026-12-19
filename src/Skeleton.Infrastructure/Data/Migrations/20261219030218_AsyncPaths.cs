using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Skeleton.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AsyncPaths : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_chat_turns_chat_sessions_session_id",
                table: "chat_turns");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_chat_sessions_tenant_id_id",
                table: "chat_sessions",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.CreateTable(
                name: "booking_confirmations",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    drop_off_day = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    event_id = table.Column<string>(type: "character varying(72)", maxLength: 72, nullable: false),
                    confirmed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_booking_confirmations", x => new { x.tenant_id, x.session_id });
                    table.ForeignKey(
                        name: "FK_booking_confirmations_chat_sessions_tenant_id_session_id",
                        columns: x => new { x.tenant_id, x.session_id },
                        principalTable: "chat_sessions",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "booking_exports",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    rows = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_booking_exports", x => new { x.tenant_id, x.id });
                });

            migrationBuilder.CreateTable(
                name: "idempotency_keys",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    fingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    reply = table.Column<string>(type: "text", nullable: true),
                    phase = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_idempotency_keys", x => new { x.tenant_id, x.key });
                });

            migrationBuilder.CreateTable(
                name: "webhook_events",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<string>(type: "character varying(72)", maxLength: 72, nullable: false),
                    booking_id = table.Column<Guid>(type: "uuid", nullable: false),
                    drop_off_day = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    claimed_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_webhook_events", x => new { x.tenant_id, x.id });
                });

            migrationBuilder.CreateIndex(
                name: "IX_chat_turns_tenant_id_session_id",
                table: "chat_turns",
                columns: new[] { "tenant_id", "session_id" });

            migrationBuilder.CreateIndex(
                name: "IX_booking_exports_tenant_id_day",
                table: "booking_exports",
                columns: new[] { "tenant_id", "day" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_idempotency_keys_tenant_id_created_at",
                table: "idempotency_keys",
                columns: new[] { "tenant_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_webhook_events_tenant_id_event_id",
                table: "webhook_events",
                columns: new[] { "tenant_id", "event_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_webhook_events_tenant_id_status_received_at",
                table: "webhook_events",
                columns: new[] { "tenant_id", "status", "received_at" });

            migrationBuilder.AddForeignKey(
                name: "FK_chat_turns_chat_sessions_tenant_id_session_id",
                table: "chat_turns",
                columns: new[] { "tenant_id", "session_id" },
                principalTable: "chat_sessions",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Cascade);

            // Tenant tables like the others: forced row-level security on app.tenant_id.
            migrationBuilder.Sql(RowLevelSecurity.TenantIsolation("webhook_events"));
            migrationBuilder.Sql(RowLevelSecurity.TenantIsolation("booking_confirmations"));
            migrationBuilder.Sql(RowLevelSecurity.TenantIsolation("booking_exports"));
            migrationBuilder.Sql(RowLevelSecurity.TenantIsolation("idempotency_keys"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_chat_turns_chat_sessions_tenant_id_session_id",
                table: "chat_turns");

            migrationBuilder.DropTable(
                name: "booking_confirmations");

            migrationBuilder.DropTable(
                name: "booking_exports");

            migrationBuilder.DropTable(
                name: "idempotency_keys");

            migrationBuilder.DropTable(
                name: "webhook_events");

            migrationBuilder.DropIndex(
                name: "IX_chat_turns_tenant_id_session_id",
                table: "chat_turns");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_chat_sessions_tenant_id_id",
                table: "chat_sessions");

            migrationBuilder.AddForeignKey(
                name: "FK_chat_turns_chat_sessions_session_id",
                table: "chat_turns",
                column: "session_id",
                principalTable: "chat_sessions",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
