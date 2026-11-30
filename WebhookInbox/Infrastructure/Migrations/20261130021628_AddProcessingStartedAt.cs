using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WebhookInbox.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddProcessingStartedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "processing_started_at",
                table: "inbox_events",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "processing_started_at",
                table: "inbox_events");
        }
    }
}
