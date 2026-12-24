using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CoreApi.Data.Entities;

[Table("pro_permission")]
public class ProPermission
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("projectnum")]
    public string? ProjectNum { get; set; }

    [Column("userid")]
    public string? UserId { get; set; }

    [Column("usergroup")]
    public string? UserGroup { get; set; }

    [Column("expired_date")]
    public string? ExpiredDate { get; set; }
}

