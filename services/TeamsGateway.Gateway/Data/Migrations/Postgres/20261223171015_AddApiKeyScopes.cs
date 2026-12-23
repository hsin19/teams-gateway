using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeamsGateway.Gateway.Data.Migrations.Postgres;

/// <inheritdoc />
public partial class _20261223171015_AddApiKeyScopes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<List<string>>(
            name: "Chats",
            table: "ApiKeys",
            type: "text[]",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "ReadOnly",
            table: "ApiKeys",
            type: "boolean",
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
