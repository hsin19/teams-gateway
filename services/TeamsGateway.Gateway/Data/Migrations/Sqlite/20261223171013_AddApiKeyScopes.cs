using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeamsGateway.Gateway.Data.Migrations.Sqlite;

/// <inheritdoc />
public partial class _20261223171013_AddApiKeyScopes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Chats",
            table: "ApiKeys",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "ReadOnly",
            table: "ApiKeys",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Chats",
            table: "ApiKeys");

        migrationBuilder.DropColumn(
            name: "ReadOnly",
            table: "ApiKeys");
    }
}
