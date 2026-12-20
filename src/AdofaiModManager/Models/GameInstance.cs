namespace AdofaiModManager.Models;

public sealed class GameInstance
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string? GameVersionOverride { get; set; }
    public bool PreferSteam { get; set; } = true;
}
