namespace LightlessSync.Utils;

public class ValueProgress<T> : Progress<T>
{
    private readonly Lock _lock = new();
    private T? _value;

    public T? Value
    {
        get
        {
            lock (_lock)
                return _value;
        }
        set
        {
            lock (_lock)
                _value = value;
        }
    }

    protected override void OnReport(T value)
    {
        Value = value;
        base.OnReport(value);
    }

    public void Report(T value)
    {
        OnReport(value);
    }

    public void Clear()
    {
        Value = default;
    }
}
