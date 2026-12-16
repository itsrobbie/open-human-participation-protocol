using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OHPP.Infrastructure.PostgreSQL.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261216010000_AddPendingDeviceRequirement")]
public sealed class AddPendingDeviceRequirement : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>("RequiresDevice", "pending_requests", type: "boolean", defaultValue: false);
        migrationBuilder.AddColumn<Guid>("RequiredDeviceId", "pending_requests", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<string>("RequiredDevicePublicKey", "pending_requests", type: "text", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("RequiredDevicePublicKey", "pending_requests");
        migrationBuilder.DropColumn("RequiredDeviceId", "pending_requests");
        migrationBuilder.DropColumn("RequiresDevice", "pending_requests");
    }
}
