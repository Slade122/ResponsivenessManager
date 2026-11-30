namespace ResponsivenessManager.ViewModels;

/// <summary>One minifilter in the file-system filter stack: placement plus live callback timing.</summary>
public sealed class DefenderFilterItem(string key, string name, string role, string description) : Observable
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Role { get; } = role;
    public string Description { get; } = description;
    private string position = "";
    private string altitude = "";
    private string volumes = "";
    private string calls = "";
    private string average = "";
    private string longest = "";
    private string longestTip = "";
    private string slow = "";
    private string verySlow = "";
    private string postOperation = "";
    public string Position { get => position; set => Set(ref position, value); }
    public string Altitude { get => altitude; set => Set(ref altitude, value); }
    public string Volumes { get => volumes; set => Set(ref volumes, value); }
    public string Calls { get => calls; set => Set(ref calls, value); }
    public string Average { get => average; set => Set(ref average, value); }
    public string Longest { get => longest; set => Set(ref longest, value); }
    public string LongestTip { get => longestTip; set => Set(ref longestTip, value); }
    public string Slow { get => slow; set => Set(ref slow, value); }
    public string VerySlow { get => verySlow; set => Set(ref verySlow, value); }
    public string PostOperation { get => postOperation; set => Set(ref postOperation, value); }

    public void Update(DefenderFilterItem item)
    {
        Position = item.Position;
        Altitude = item.Altitude;
        Volumes = item.Volumes;
        Calls = item.Calls;
        Average = item.Average;
        Longest = item.Longest;
        LongestTip = item.LongestTip;
        Slow = item.Slow;
        VerySlow = item.VerySlow;
        PostOperation = item.PostOperation;
    }
}