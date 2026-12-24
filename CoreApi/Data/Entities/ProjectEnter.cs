using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CoreApi.Data.Entities;

[Table("project_enter")]
public class ProjectEnter
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("projectnum")]
    public string? ProjectNum { get; set; }

    [Column("register_userid")]
    public string? RegisterUserId { get; set; }
}

