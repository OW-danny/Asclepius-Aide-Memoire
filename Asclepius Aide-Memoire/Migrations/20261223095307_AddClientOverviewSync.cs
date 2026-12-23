using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Asclepius_Aide_Memoire.Migrations
{
    /// <inheritdoc />
    public partial class AddClientOverviewSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ClientActiveMedicines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ClientUserId = table.Column<string>(type: "TEXT", nullable: false),
                    ClientEmail = table.Column<string>(type: "TEXT", nullable: false),
                    MedicineName = table.Column<string>(type: "TEXT", maxLength: 150, nullable: false),
                    DoseStrength = table.Column<string>(type: "TEXT", nullable: false),
                    Form = table.Column<string>(type: "TEXT", nullable: false),
                    StockDisplay = table.Column<string>(type: "TEXT", nullable: false),
                    IsLowStock = table.Column<bool>(type: "INTEGER", nullable: false),
                    IntakesPerDay = table.Column<int>(type: "INTEGER", nullable: false),
                    DurationText = table.Column<string>(type: "TEXT", nullable: false),
                    IsChronic = table.Column<bool>(type: "INTEGER", nullable: false),
                    ChronicConditionName = table.Column<string>(type: "TEXT", nullable: true),
                    Instructions = table.Column<string>(type: "TEXT", nullable: true),
                    SyncedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientActiveMedicines", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ClientChronicConditions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ClientUserId = table.Column<string>(type: "TEXT", nullable: false),
                    ClientEmail = table.Column<string>(type: "TEXT", nullable: false),
                    ConditionName = table.Column<string>(type: "TEXT", maxLength: 150, nullable: false),
                    DiagnosedDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Notes = table.Column<string>(type: "TEXT", nullable: true),
                    SyncedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientChronicConditions", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClientActiveMedicines");

            migrationBuilder.DropTable(
                name: "ClientChronicConditions");
        }
    }
}
