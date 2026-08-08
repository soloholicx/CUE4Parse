using CUE4Parse_Conversion.Options;
﻿using CUE4Parse.UE4.Assets.Exports.Material;

namespace CUE4Parse_Conversion.Formats.Materials;

public interface IMaterialExportFormat : IExportFormat
{
    public ExportFile Build(string objectName, ExportOptions options, CMaterialParams2 parameters, string packageDirectory = "");
}

