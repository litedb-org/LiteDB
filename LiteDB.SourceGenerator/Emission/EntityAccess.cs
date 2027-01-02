using System.Collections.Generic;
using System.Linq;
using System.Text;

using LiteDB.SourceGenerator.Models;

namespace LiteDB.SourceGenerator.Emission;

/// <summary>
/// How generated code creates an entity and sets its properties: directly where C# allows it, otherwise with methods
/// that the runtime binds to the constructor or setter. An object initializer would not do for required members and
/// init-only properties: it cannot leave the initial value of a property whose field is missing.
/// </summary>
/// <param name="model">The type of the entity.</param>
/// <param name="suffix">What the names of the methods for this entity end with.</param>
internal sealed class EntityAccess(ModelDescriptor model, string suffix)
{
    private const string Attribute = "        [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.";

    public ModelDescriptor Model { get; } = model;

    public string GetCreation(IEnumerable<string> arguments) =>
        (Model.Constructor.UseAccessor ? "Construct" + suffix : "new " + Model.TypeName) + "(" + string.Join(", ", arguments) + ")";

    /// <summary>What comes before and after the value in the statement that sets a property of "entity".</summary>
    public (string Start, string End) GetAssignment(PropertyDescriptor property, string entity = "entity") => property.Setter is SetterKind.Accessor or SetterKind.Hidden
        ? (GetSetterName(property) + "(" + entity + ", ", ");")
        : (entity + "." + property.Identifier + " = ", ";");

    /// <summary>The expression that tells whether a property with a hidden setter has one.</summary>
    public string GetHasSetter(PropertyDescriptor property) => "Has" + GetSetterName(property) + "()";

    /// <summary>Append the methods that <see cref="GetCreation"/> and <see cref="GetAssignment"/> use.</summary>
    public void AppendAccessors(StringBuilder source)
    {
        if (Model.Constructor.UseAccessor)
        {
            var parameters = Model.Constructor.Parameters.Select((name, index) =>
                Model.Properties.First(property => property.Name == name).Value.TypeName + " argument" + index);
            source.AppendLine();
            source.Append(Attribute).AppendLine("Constructor)]");
            source.Append("        private static extern ").Append(Model.TypeName).Append(" Construct").Append(suffix).Append('(').Append(string.Join(", ", parameters)).AppendLine(");");
        }

        foreach (var property in Model.Properties)
        {
            if (property.Setter is not SetterKind.Accessor and not SetterKind.Hidden)
            {
                continue;
            }

            var name = GetSetterName(property);
            var parameters = "(" + property.DeclaringTypeName + " entity, " + property.Value.TypeName + " value)";
            source.AppendLine();
            source.Append(Attribute).Append("Method, Name = \"set_").Append(property.Name).AppendLine("\")]");
            source.Append("        private static extern void ").Append(name).Append(parameters).AppendLine(";");
            if (property.Setter == SetterKind.Hidden)
            {
                AppendHiddenSetter(source, name);
            }
        }
    }

    /// <summary>
    /// Append a method that tells, once per program, whether the property has a setter: a call without an entity never gets into it.
    /// </summary>
    private static void AppendHiddenSetter(StringBuilder source, string name)
    {
        source.AppendLine($$"""

                    private static int has{{name}};

                    private static bool Has{{name}}()
                    {
                        if (has{{name}} == 0) has{{name}} = Find{{name}}() ? 1 : 2;
                        return has{{name}} == 1;
                    }

                    private static bool Find{{name}}()
                    {
                        try { {{name}}(null!, default!); }
                        catch (global::System.MissingMethodException) { return false; }
                        catch (global::System.NullReferenceException) { }
                        return true;
                    }
            """);
    }

    private string GetSetterName(PropertyDescriptor property) => "Set" + suffix + "_" + property.Name;
}
