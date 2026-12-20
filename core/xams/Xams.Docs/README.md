# Xams.Docs

Documentation generator for Xams.Core library. Automatically generates comprehensive API reference documentation from XML comments and reflection.

## Usage

Generate API documentation for Xams.Core:

```bash
cd aspnet/Xams.Docs
dotnet run
```

Or run directly from your IDE (Rider, Visual Studio, VS Code).

This will:
1. Load `Xams.Core.dll` and `Xams.Core.xml` from `../Xams.Core/bin/Debug/net8.0/`
2. Extract all public APIs using reflection
3. Parse XML documentation comments
4. Generate markdown documentation at `../Xams.Core/XAMS_CORE_API.md`

**Note:** Paths are computed relative to the executable location, so it works from both command line and IDE.

## Output

The generated documentation includes:

- **Table of Contents** - Organized by namespace
- **Type Signatures** - Classes, interfaces, enums, structs, attributes
- **Properties** - With types and accessors (get/set)
- **Methods** - With full signatures, parameters, return types, and generic constraints
- **Enum Values** - All values with documentation
- **XML Documentation** - Summary, remarks, parameters, returns, examples
- **Inheritance** - Base classes and implemented interfaces

## Requirements

- .NET 8.0
- Xams.Core must be built first (`dotnet build` in Xams.Core directory)
- Xams.Core.csproj must have `<GenerateDocumentationFile>true</GenerateDocumentationFile>`

## Example Workflow

```bash
# Build Xams.Core to generate DLL and XML
cd aspnet/Xams.Core
dotnet build

# Generate documentation
cd ../Xams.Docs
dotnet run
```

The output file will be created at: `aspnet/Xams.Core/XAMS_CORE_API.md`
