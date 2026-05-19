namespace Turing_Backend.Models;

public class User
{
    public int Id { get; set; }
    public string Login { get; set; } = "";
    public string Password { get; set; } = "";
    public string FullName { get; set; } = "";
    public string Role { get; set; } = "";
    public int? GroupId { get; set; }
    public int Version { get; set; }
}
