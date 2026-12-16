using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OHPP.Infrastructure.PostgreSQL.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261216000000_AddPendingRequestDelegate")]
public sealed class AddPendingRequestDelegate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "DelegatedToUserId",
            table: "pending_requests",
            type: "uuid",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "DelegatedToUserId", table: "pending_requests");
    }
}
