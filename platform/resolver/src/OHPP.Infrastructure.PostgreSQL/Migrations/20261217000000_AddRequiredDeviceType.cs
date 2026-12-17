using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OHPP.Infrastructure.PostgreSQL.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261217000000_AddRequiredDeviceType")]
public sealed class AddRequiredDeviceType : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("RequiredDeviceType", "pending_requests", type: "text", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("RequiredDeviceType", "pending_requests");
    }
}
