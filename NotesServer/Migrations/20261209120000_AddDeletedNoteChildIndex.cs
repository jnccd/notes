using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NotesServer.Migrations
{
    /// <inheritdoc />
    public partial class AddDeletedNoteChildIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The position a deleted note had among its parent's subnotes, so restoring a deletion
            // can put the subtree back in the order it was deleted in. Rows written before this
            // column existed restore at position 0, which is the best that can be recovered for them.
            migrationBuilder.AddColumn<int>(
                name: "ChildIndex",
                table: "DeletedNotes",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChildIndex",
                table: "DeletedNotes");
        }
    }
}
