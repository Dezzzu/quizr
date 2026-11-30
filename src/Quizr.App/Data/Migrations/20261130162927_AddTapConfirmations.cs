using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Quizr.App.Data.Migrations;

/// <inheritdoc />
public partial class AddTapConfirmations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "TapConfirmations",
            columns: table => new
            {
                Id = table
                    .Column<long>(type: "bigint", nullable: false)
                    .Annotation(
                        "Npgsql:ValueGenerationStrategy",
                        NpgsqlValueGenerationStrategy.IdentityByDefaultColumn
                    ),
                PlayerId = table.Column<long>(type: "bigint", nullable: false),
                GameId = table.Column<long>(type: "bigint", nullable: false),
                Action = table.Column<int>(type: "integer", nullable: false),
                ArmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TapConfirmations", x => x.Id);
                table.ForeignKey(
                    name: "FK_TapConfirmations_Games_GameId",
                    column: x => x.GameId,
                    principalTable: "Games",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict
                );
                table.ForeignKey(
                    name: "FK_TapConfirmations_Players_PlayerId",
                    column: x => x.PlayerId,
                    principalTable: "Players",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateIndex(name: "IX_TapConfirmations_GameId", table: "TapConfirmations", column: "GameId");

        migrationBuilder.CreateIndex(
            name: "IX_TapConfirmations_PlayerId_GameId_Action",
            table: "TapConfirmations",
            columns: new[] { "PlayerId", "GameId", "Action" },
            unique: true
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "TapConfirmations");
    }
}
