namespace ResponsivenessManager.ViewModels;

public sealed class DefenderComponentItem(string key, string name, string role, string status,
    string first, string second, string third) : Observable
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Role { get; } = role;
    private string status = status;
    private string first = first;
    private string second = second;
    private string third = third;
    public string Status { get => status; private set => Set(ref status, value); }
    public string First { get => first; private set => Set(ref first, value); }
    public string Second { get => second; private set => Set(ref second, value); }
    public string Third { get => third; private set => Set(ref third, value); }

    public void Update(DefenderComponentItem item)
    {
        Status = item.Status;
        First = item.First;
        Second = item.Second;
        Third = item.Third;
    }
}