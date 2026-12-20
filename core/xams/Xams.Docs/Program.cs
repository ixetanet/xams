using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

// Use AppContext.BaseDirectory which is the directory containing the executable
// Then navigate to the solution directory structure
var baseDir = AppContext.BaseDirectory; // .../Xams.Docs/bin/Debug/net8.0/
var projectDir = Path.GetFullPath(Path.Combine(baseDir, "../../..")); // .../Xams.Docs/
var xamsCoreBinDir = Path.GetFullPath(Path.Combine(projectDir, "../Xams.Core/bin/Debug/net8.0"));
var xamsCoreProjectDir = Path.GetFullPath(Path.Combine(projectDir, "../Xams.Core"));

var assemblyPath = Path.Combine(xamsCoreBinDir, "Xams.Core.dll");
var xmlPath = Path.Combine(xamsCoreBinDir, "Xams.Core.xml");
var outputPath = Path.Combine(xamsCoreProjectDir, "XAMS_CORE_API.md");

Console.WriteLine($"Loading assembly: {assemblyPath}");
Console.WriteLine($"Loading XML docs: {xmlPath}");

// Verify files exist
if (!File.Exists(assemblyPath))
{
    Console.WriteLine($"Error: Assembly not found at {assemblyPath}");
    Console.WriteLine("Please build Xams.Core first: cd ../Xams.Core && dotnet build");
    return;
}

if (!File.Exists(xmlPath))
{
    Console.WriteLine($"Error: XML documentation not found at {xmlPath}");
    Console.WriteLine("Ensure Xams.Core.csproj has <GenerateDocumentationFile>true</GenerateDocumentationFile>");
    return;
}

// Get all DLLs in the directory for resolver
var resolver = new PathAssemblyResolver(
    Directory.GetFiles(xamsCoreBinDir, "*.dll")
    .Concat(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"))
);

using (var mlc = new MetadataLoadContext(resolver))
{
    var assembly = mlc.LoadFromAssemblyPath(assemblyPath);

    // Load XML documentation
    var xmlDoc = XDocument.Load(xmlPath);
    var members = xmlDoc.Descendants("member")
        .ToDictionary(
            x => x.Attribute("name")?.Value ?? "",
            x => x
        );

    var sb = new StringBuilder();

    sb.AppendLine("# Xams.Core API Reference");
    sb.AppendLine();
    sb.AppendLine("Auto-generated API documentation for Xams.Core library.");
    sb.AppendLine($"**Generated:** {DateTime.Now:yyyy-MM-dd HH:mm:ss} | **Version:** {assembly.GetName().Version}");
    sb.AppendLine();

    // Get all public types
    var types = assembly.GetTypes()
        .Where(t => t.IsPublic || t.IsNestedPublic)
        .OrderBy(t => t.Namespace)
        .ThenBy(t => t.Name)
        .ToList();

    // Group by namespace
    var namespaces = types.GroupBy(t => t.Namespace ?? "Global").OrderBy(g => g.Key);

    // Generate documentation for each namespace
    foreach (var ns in namespaces)
    {
        sb.AppendLine($"## {ns.Key}");
        sb.AppendLine();

        foreach (var type in ns.OrderBy(t => GetTypeCategory(t)).ThenBy(t => t.Name))
        {
            try
            {
                // Skip types that have dependency issues
                if (!CanDocumentType(type))
                {
                    Console.WriteLine($"Skipping {type.Name} - dependency issues");
                    continue;
                }

                DocumentType(type, members, sb);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: Skipped {type.Name} - {ex.Message}");
            }
        }
    }

    // Write to file
    File.WriteAllText(outputPath, sb.ToString());
    Console.WriteLine($"Generated: {outputPath}");
    Console.WriteLine($"File size: {new FileInfo(outputPath).Length / 1024} KB");
}

static bool CanDocumentType(Type type)
{
    try
    {
        // Try to access type members - will throw if dependencies are missing
        _ = type.IsInterface;
        _ = type.IsEnum;
        _ = type.BaseType;
        _ = type.GetInterfaces();
        return true;
    }
    catch
    {
        return false;
    }
}

static string GetTypeCategory(Type type)
{
    try
    {
        if (type.IsInterface) return "Interface";
        if (type.IsEnum) return "Enum";
        if (type.IsValueType) return "Struct";
        if (type.IsClass && type.IsAbstract && type.IsSealed) return "Static Class";
        if (type.IsClass && type.IsAbstract) return "Abstract Class";
        if (type.BaseType?.Name == "Attribute") return "Attribute";
        return "Class";
    }
    catch
    {
        return "Class";
    }
}

static string GetFriendlyTypeName(Type type)
{
    if (!type.IsGenericType)
        return type.Name;

    var name = type.Name.Contains('`') ? type.Name.Substring(0, type.Name.IndexOf('`')) : type.Name;
    var args = string.Join(", ", type.GetGenericArguments().Select(t => t.Name));
    return $"{name}<{args}>";
}

static string GetFriendlyTypeNameWithNullability(Type type, ParameterInfo? parameter = null, PropertyInfo? property = null)
{
    // Handle nullable value types (int?, Guid?, etc.) - convert Nullable<T> to T?
    // First try the standard way
    var underlyingType = Nullable.GetUnderlyingType(type);
    if (underlyingType != null)
        return GetFriendlyTypeName(underlyingType) + "?";

    // Alternative check for MetadataLoadContext compatibility
    if (type.IsGenericType && type.Name.StartsWith("Nullable`"))
    {
        var genericArgs = type.GetGenericArguments();
        if (genericArgs.Length == 1)
            return GetFriendlyTypeName(genericArgs[0]) + "?";
    }

    // Get the base type name
    string typeName = GetFriendlyTypeName(type);

    // Check for nullable reference types
    bool isNullable = false;

    if (parameter != null)
    {
        isNullable = IsNullableReferenceTypeParameter(parameter);
    }
    else if (property != null)
    {
        isNullable = IsNullableReferenceTypeProperty(property);
    }

    if (isNullable && !type.IsValueType)
        typeName += "?";

    return typeName;
}

static bool IsNullableReferenceTypeParameter(ParameterInfo parameter)
{
    // Check for NullableAttribute on the parameter
    // Byte value: 0 = oblivious, 1 = not nullable, 2 = nullable
    try
    {
        var nullable = parameter.CustomAttributes
            .FirstOrDefault(x => x.AttributeType.Name == "NullableAttribute");

        if (nullable != null && nullable.ConstructorArguments.Count > 0)
        {
            var arg = nullable.ConstructorArguments[0].Value;

            // Single byte value
            if (arg is byte b)
                return b == 2;

            // Array of bytes (for complex types like generics)
            if (arg is System.Collections.ObjectModel.ReadOnlyCollection<CustomAttributeTypedArgument> array)
                return array.Count > 0 && array[0].Value is byte bb && bb == 2;
        }
    }
    catch
    {
        // If we can't determine nullability, assume not nullable
    }

    return false;
}

static bool IsNullableReferenceTypeProperty(PropertyInfo property)
{
    // Check for NullableAttribute on the property
    try
    {
        var nullable = property.CustomAttributes
            .FirstOrDefault(x => x.AttributeType.Name == "NullableAttribute");

        if (nullable != null && nullable.ConstructorArguments.Count > 0)
        {
            var arg = nullable.ConstructorArguments[0].Value;

            if (arg is byte b)
                return b == 2;

            if (arg is System.Collections.ObjectModel.ReadOnlyCollection<CustomAttributeTypedArgument> array)
                return array.Count > 0 && array[0].Value is byte bb && bb == 2;
        }
    }
    catch
    {
        // If we can't determine nullability, assume not nullable
    }

    return false;
}

static string GetXmlDocumentation(string memberName, Dictionary<string, XElement> members)
{
    if (!members.TryGetValue(memberName, out var element))
        return "";

    var summary = element.Element("summary")?.Value.Trim();
    var remarks = element.Element("remarks")?.Value.Trim();
    var returns = element.Element("returns")?.Value.Trim();
    var examples = element.Elements("example").Select(e => e.Value.Trim()).ToList();

    var doc = new StringBuilder();
    if (!string.IsNullOrWhiteSpace(summary))
        doc.AppendLine(summary);
    if (!string.IsNullOrWhiteSpace(remarks))
        doc.AppendLine($"\n*{remarks}*");
    if (!string.IsNullOrWhiteSpace(returns))
        doc.AppendLine($"\n**Returns:** {returns}");
    if (examples.Any())
    {
        doc.AppendLine("\n**Example:**");
        foreach (var ex in examples)
            doc.AppendLine($"```\n{ex}\n```");
    }

    return doc.ToString();
}

static List<XElement> GetParameterDocs(string memberName, Dictionary<string, XElement> members)
{
    if (!members.TryGetValue(memberName, out var element))
        return new List<XElement>();

    return element.Elements("param").ToList();
}

static void DocumentType(Type type, Dictionary<string, XElement> members, StringBuilder sb)
{
    var category = GetTypeCategory(type);

    sb.AppendLine($"### {category}: {GetFriendlyTypeName(type)}");

    // Type documentation
    var typeKey = $"T:{type.FullName}";
    var typeDoc = GetXmlDocumentation(typeKey, members);
    if (!string.IsNullOrWhiteSpace(typeDoc))
    {
        sb.AppendLine(typeDoc);
    }

    // Inheritance
    if (type.BaseType != null && type.BaseType.Name != "Object" && type.BaseType.Name != "ValueType")
    {
        sb.AppendLine($"**Inherits:** `{type.BaseType.Name}`");
    }

    // Interfaces (skip for enums as they're always the same)
    if (!type.IsEnum)
    {
        var interfaces = type.GetInterfaces()
            .Where(i => i.IsPublic && !IsSystemObjectInterface(i))
            .ToList();
        if (interfaces.Any())
        {
            sb.AppendLine($"**Implements:** {string.Join(", ", interfaces.Select(i => $"`{i.Name}`"))}");
        }
    }

    // Enum values
    if (type.IsEnum)
    {
        sb.AppendLine("**Values:** ");
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.Static);
        var enumValues = new List<string>();
        foreach (var field in fields)
        {
            var fieldKey = $"F:{type.FullName}.{field.Name}";
            var fieldDoc = GetXmlDocumentation(fieldKey, members);

            if (!string.IsNullOrWhiteSpace(fieldDoc))
                enumValues.Add($"`{field.Name}` - {fieldDoc.Trim()}");
            else
                enumValues.Add($"`{field.Name}`");
        }
        sb.AppendLine(string.Join(", ", enumValues));
    }
    else
    {
        // Constructors (important for attributes and other classes)
        var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Where(c => !c.IsStatic)
            .OrderBy(c => c.GetParameters().Length)
            .ToList();

        if (constructors.Any())
        {
            sb.AppendLine("**Constructors:**");

            foreach (var ctor in constructors)
            {
                var paramTypes = ctor.GetParameters()
                    .Select(p => p.ParameterType.FullName ?? p.ParameterType.Name)
                    .ToArray();
                var ctorKey = $"M:{type.FullName}.#ctor";
                if (paramTypes.Length > 0)
                    ctorKey += $"({string.Join(",", paramTypes)})";

                var ctorDoc = GetXmlDocumentation(ctorKey, members);
                var paramDocs = GetParameterDocs(ctorKey, members);

                // Constructor signature
                var parameters = string.Join(", ", ctor.GetParameters().Select(p =>
                {
                    var paramType = GetFriendlyTypeNameWithNullability(p.ParameterType, p);
                    var paramName = p.Name;
                    var defaultValue = "";

                    // Use RawDefaultValue for MetadataLoadContext compatibility
                    try
                    {
                        var rawDefault = p.RawDefaultValue;
                        if (rawDefault != DBNull.Value && p.Attributes.HasFlag(ParameterAttributes.HasDefault))
                        {
                            if (rawDefault == null)
                                defaultValue = " = null";
                            else if (rawDefault is string)
                                defaultValue = $" = \"{rawDefault}\"";
                            else if (rawDefault is bool)
                                defaultValue = $" = {rawDefault.ToString().ToLower()}";
                            else
                                defaultValue = $" = {rawDefault}";
                        }
                    }
                    catch
                    {
                        // If we can't get default value, just omit it
                    }

                    return $"{paramType} {paramName}{defaultValue}";
                }));

                sb.Append($"• `{type.Name}({parameters})`");

                // Add documentation inline if it exists
                if (!string.IsNullOrWhiteSpace(ctorDoc) || paramDocs.Any())
                {
                    sb.AppendLine();
                    if (!string.IsNullOrWhiteSpace(ctorDoc))
                    {
                        sb.AppendLine($"  {ctorDoc.Trim()}");
                    }
                    if (paramDocs.Any())
                    {
                        foreach (var paramDoc in paramDocs)
                        {
                            var paramName = paramDoc.Attribute("name")?.Value;
                            var paramDesc = paramDoc.Value.Trim();
                            sb.AppendLine($"  - `{paramName}`: {paramDesc}");
                        }
                    }
                }
                else
                {
                    sb.AppendLine();
                }
            }
        }

        // Properties - defensive enumeration to handle types that can't be resolved
        try
        {
            var propertiesRaw = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            var propertiesList = new List<(PropertyInfo prop, string doc)>();

            foreach (var prop in propertiesRaw)
            {
                try
                {
                    if (prop.IsSpecialName) continue;

                    // Try to access property metadata - this may fail for unresolvable types
                    var propKey = $"P:{type.FullName}.{prop.Name}";
                    var propDoc = GetXmlDocumentation(propKey, members);
                    var propType = GetFriendlyTypeNameWithNullability(prop.PropertyType, property: prop);
                    var getSet = new List<string>();
                    if (prop.CanRead) getSet.Add("get");
                    if (prop.CanWrite) getSet.Add("set");

                    var propString = $"• `{prop.Name}`: `{propType}` {{ {string.Join("; ", getSet)} }}";
                    if (!string.IsNullOrWhiteSpace(propDoc))
                    {
                        propString += $" - {propDoc.Trim()}";
                    }

                    propertiesList.Add((prop, propString));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  Skipping property {prop.Name} on {type.Name} - {ex.Message}");
                }
            }

            if (propertiesList.Any())
            {
                sb.AppendLine("**Properties:**");
                foreach (var (prop, doc) in propertiesList.OrderBy(x => x.prop.Name))
                {
                    sb.AppendLine(doc);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Warning: Could not enumerate properties for {type.Name} - {ex.Message}");
        }

        // Methods - defensive enumeration to handle types that can't be resolved
        try
        {
            var methodsRaw = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            var methodsList = new List<(MethodInfo method, string doc)>();

            foreach (var method in methodsRaw)
            {
                try
                {
                    if (method.IsSpecialName || IsSystemObjectMethod(method)) continue;

                    // Try to access method metadata - this may fail for unresolvable types
                    var paramTypes = method.GetParameters()
                        .Select(p => p.ParameterType.FullName ?? p.ParameterType.Name)
                        .ToArray();
                    var methodKey = $"M:{type.FullName}.{method.Name}";
                    if (paramTypes.Length > 0)
                        methodKey += $"({string.Join(",", paramTypes)})";

                    var methodDoc = GetXmlDocumentation(methodKey, members);
                    var paramDocs = GetParameterDocs(methodKey, members);

                    // Method signature
                    var returnType = method.ReturnType.Name == "Void" ? "void" : GetFriendlyTypeNameWithNullability(method.ReturnType);
                    var parameters = string.Join(", ", method.GetParameters().Select(p =>
                    {
                        var paramType = GetFriendlyTypeNameWithNullability(p.ParameterType, p);
                        var paramName = p.Name;
                        var defaultValue = "";

                        // Use RawDefaultValue for MetadataLoadContext compatibility
                        try
                        {
                            var rawDefault = p.RawDefaultValue;
                            if (rawDefault != DBNull.Value && p.Attributes.HasFlag(ParameterAttributes.HasDefault))
                            {
                                if (rawDefault == null)
                                    defaultValue = " = null";
                                else if (rawDefault is string s)
                                    defaultValue = $" = \"{s}\"";
                                else if (rawDefault is bool b)
                                    defaultValue = $" = {b.ToString().ToLower()}";
                                else
                                    defaultValue = $" = {rawDefault}";
                            }
                        }
                        catch
                        {
                            // If we can't get default value, just omit it
                        }

                        return $"{paramType} {paramName}{defaultValue}";
                    }));

                    var genericConstraints = "";
                    if (method.IsGenericMethod)
                    {
                        var constraints = method.GetGenericArguments()
                            .Where(t => t.GetGenericParameterConstraints().Any() ||
                                       (t.GenericParameterAttributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0)
                            .Select(t => {
                                var cons = new List<string>();
                                if ((t.GenericParameterAttributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0)
                                    cons.Add("class");
                                if ((t.GenericParameterAttributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0)
                                    cons.Add("struct");
                                cons.AddRange(t.GetGenericParameterConstraints().Select(c => c.Name));
                                if ((t.GenericParameterAttributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0 &&
                                    (t.GenericParameterAttributes & GenericParameterAttributes.NotNullableValueTypeConstraint) == 0)
                                    cons.Add("new()");
                                return cons.Any() ? $" where {t.Name} : {string.Join(", ", cons)}" : "";
                            });
                        genericConstraints = string.Join("", constraints);
                    }

                    var methodString = $"• `{method.Name}({parameters})`: `{returnType}`{genericConstraints}";

                    // Add documentation inline if it exists
                    if (!string.IsNullOrWhiteSpace(methodDoc) || paramDocs.Any())
                    {
                        methodString += "\n";
                        if (!string.IsNullOrWhiteSpace(methodDoc))
                        {
                            methodString += $"  {methodDoc.Trim()}\n";
                        }
                        if (paramDocs.Any())
                        {
                            foreach (var paramDoc in paramDocs)
                            {
                                var paramName = paramDoc.Attribute("name")?.Value;
                                var paramDesc = paramDoc.Value.Trim();
                                methodString += $"  - `{paramName}`: {paramDesc}\n";
                            }
                        }
                    }

                    methodsList.Add((method, methodString));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  Skipping method {method.Name} on {type.Name} - {ex.Message}");
                }
            }

            if (methodsList.Any())
            {
                sb.AppendLine("**Methods:**");
                foreach (var (method, doc) in methodsList.OrderBy(x => x.method.Name))
                {
                    sb.AppendLine(doc);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Warning: Could not enumerate methods for {type.Name} - {ex.Message}");
        }

        // Fields - defensive enumeration to handle types that can't be resolved
        try
        {
            var fieldsRaw = type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            var fieldsList = new List<(FieldInfo field, string doc)>();

            foreach (var field in fieldsRaw)
            {
                try
                {
                    if (!field.IsLiteral && !field.IsInitOnly) continue;

                    // Try to access field metadata - this may fail for unresolvable types
                    var fieldKey = $"F:{type.FullName}.{field.Name}";
                    var fieldDoc = GetXmlDocumentation(fieldKey, members);

                    var fieldString = $"• `{field.Name}`: `{GetFriendlyTypeName(field.FieldType)}`";
                    if (!string.IsNullOrWhiteSpace(fieldDoc))
                    {
                        fieldString += $" - {fieldDoc.Trim()}";
                    }

                    fieldsList.Add((field, fieldString));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  Skipping field {field.Name} on {type.Name} - {ex.Message}");
                }
            }

            if (fieldsList.Any())
            {
                sb.AppendLine("**Fields:**");
                foreach (var (field, doc) in fieldsList.OrderBy(x => x.field.Name))
                {
                    sb.AppendLine(doc);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Warning: Could not enumerate fields for {type.Name} - {ex.Message}");
        }
    }

    sb.AppendLine();
}

static bool IsSystemObjectMethod(MethodInfo method)
{
    // Skip common System.Object methods
    var objectMethods = new[] { "Equals", "GetHashCode", "GetType", "ToString", "ReferenceEquals", "MemberwiseClone" };
    return objectMethods.Contains(method.Name);
}

static bool IsSystemObjectInterface(Type interfaceType)
{
    // Skip common interfaces that all types implement
    var commonInterfaces = new[] { "IComparable", "ISpanFormattable", "IFormattable", "IConvertible" };
    return commonInterfaces.Contains(interfaceType.Name);
}
