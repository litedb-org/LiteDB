using System;
using System.Collections.Generic;

namespace LiteDB.AotTests;

public abstract class HiddenSetterBase
{
    protected HiddenSetterBase(List<int>? numbers) => Numbers = numbers ?? [];

    public List<int> Numbers { get; private set; }
}

/// <summary>The constructor changes, replaces or ignores its arguments, so the result depends on the setters.</summary>
public class HiddenSetterPart : HiddenSetterBase
{
    private readonly int _increased;
    private string? _logged;

    public HiddenSetterPart(string? name, string? password, int ignored, int increased, string? logged, List<int>? numbers) : base(numbers)
    {
        Name = name;
        Password = "hash of " + password;
        _increased = increased + 1;
        _logged = logged + "!";
    }

    public string? Name { get; private set; }
    public string? Password { get; internal set; }
    public int Ignored { get; private protected set; }

    /// <summary>Has no setter, so an entity that is read has the value of the constructor.</summary>
    public int Increased
    {
        get
        {
            GetterCalls++;
            return _increased;
        }
    }

    /// <summary>The setter has an effect of its own.</summary>
    public string? Logged
    {
        get => _logged;
        private set
        {
            SetterCalls++;
            _logged = value;
        }
    }

    public static int GetterCalls { get; set; }
    public static int SetterCalls { get; set; }

    public void Rename(string name) => Name = name;
}

/// <summary>The setter throws the exception that also says that there is no setter.</summary>
public class ThrowingSetterPart(int number)
{
    public static int SetterCalls { get; set; }

    public int Number
    {
        get => number + 1;
        private set
        {
            SetterCalls++;
            throw new MissingMethodException("from the setter for " + value);
        }
    }
}

public abstract class HiddenIdSetterBase(int id)
{
    public int Id { get; private set; } = id;
    public string? Text { get; set; }
}

public abstract class NoIdSetterBase(int id)
{
    public int Id { get; } = id;
    public string? Text { get; set; }
}
