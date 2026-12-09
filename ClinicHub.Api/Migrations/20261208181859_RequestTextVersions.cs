using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClinicHub.Api.Migrations
{
    /// <inheritdoc />
    public partial class RequestTextVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PreviousVersionId",
                table: "SmsRequests",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReplacedAt",
                table: "SmsRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReplacedById",
                table: "SmsRequests",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SmsRequests_PreviousVersionId",
                table: "SmsRequests",
                column: "PreviousVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_SmsRequests_ReplacedById",
                table: "SmsRequests",
                column: "ReplacedById");

            migrationBuilder.AddForeignKey(
                name: "FK_SmsRequests_SmsRequests_PreviousVersionId",
                table: "SmsRequests",
                column: "PreviousVersionId",
                principalTable: "SmsRequests",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_SmsRequests_SmsRequests_ReplacedById",
                table: "SmsRequests",
                column: "ReplacedById",
                principalTable: "SmsRequests",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SmsRequests_SmsRequests_PreviousVersionId",
                table: "SmsRequests");

            migrationBuilder.DropForeignKey(
                name: "FK_SmsRequests_SmsRequests_ReplacedById",
                table: "SmsRequests");

            migrationBuilder.DropIndex(
                name: "IX_SmsRequests_PreviousVersionId",
                table: "SmsRequests");

            migrationBuilder.DropIndex(
                name: "IX_SmsRequests_ReplacedById",
                table: "SmsRequests");

            migrationBuilder.DropColumn(
                name: "PreviousVersionId",
                table: "SmsRequests");

            migrationBuilder.DropColumn(
                name: "ReplacedAt",
                table: "SmsRequests");

            migrationBuilder.DropColumn(
                name: "ReplacedById",
                table: "SmsRequests");
        }
    }
}
