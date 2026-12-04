using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ClinicHub.Api.Migrations
{
    /// <inheritdoc />
    public partial class PublishingStats : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Comments",
                schema: "publishing",
                table: "PostTargets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Likes",
                schema: "publishing",
                table: "PostTargets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Reposts",
                schema: "publishing",
                table: "PostTargets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StatsAt",
                schema: "publishing",
                table: "PostTargets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Views",
                schema: "publishing",
                table: "PostTargets",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ChannelStats",
                schema: "publishing",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ChannelId = table.Column<int>(type: "integer", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Subscribers = table.Column<int>(type: "integer", nullable: false),
                    CollectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelStats", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChannelStats_Channels_ChannelId",
                        column: x => x.ChannelId,
                        principalSchema: "publishing",
                        principalTable: "Channels",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelStats_ChannelId_Day",
                schema: "publishing",
                table: "ChannelStats",
                columns: new[] { "ChannelId", "Day" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChannelStats",
                schema: "publishing");

            migrationBuilder.DropColumn(
                name: "Comments",
                schema: "publishing",
                table: "PostTargets");

            migrationBuilder.DropColumn(
                name: "Likes",
                schema: "publishing",
                table: "PostTargets");

            migrationBuilder.DropColumn(
                name: "Reposts",
                schema: "publishing",
                table: "PostTargets");

            migrationBuilder.DropColumn(
                name: "StatsAt",
                schema: "publishing",
                table: "PostTargets");

            migrationBuilder.DropColumn(
                name: "Views",
                schema: "publishing",
                table: "PostTargets");
        }
    }
}
