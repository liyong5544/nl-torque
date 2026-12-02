using Nl.Torque.Models;
using Nl.Torque.Services;

public sealed class ToolTypeConfigurationWorkflow(string storePath)
{
    public void Apply(ToolTypeWrite input, Action authorize)
    {
        authorize();
        string? uploaded = null;
        try
        {
            var writeStore = new ToolStore(storePath, authorize);
            writeStore.Initialize();
            var name = input.Name?.Trim() ?? ""; var oldName = input.OldName?.Trim() ?? "";
            if (name == ToolRecord.PulseToolType || oldName == ToolRecord.PulseToolType)
                throw new ArgumentException("该工具类型已归档。");
            if (input.Action == "create")
            {
                if (name.Length is < 1 or > 64) throw new ArgumentException("类型名称须为 1–64 个字符。");
                if (!string.IsNullOrEmpty(input.Image)) uploaded = ToolImages.Save(input.Image, storePath);
                writeStore.SaveToolType(null, new ToolTypeRecord { Name = name, ImageFile = uploaded ?? "" });
                uploaded = null;
            }
            else
            {
                var old = writeStore.LoadToolTypes().FirstOrDefault(x => string.Equals(x.Name, oldName, StringComparison.Ordinal)) ?? throw new ArgumentException("工具类型不存在，请刷新列表。");
                if (input.Action == "delete") writeStore.DeleteToolType(old.Name);
                else if (input.Action == "rename")
                {
                    if (name.Length is < 1 or > 64) throw new ArgumentException("类型名称须为 1–64 个字符。");
                    var builtinImage = old.Name switch { "卡塔扳手" => "kata_wrench.png", "离合器工具" or "拧紧机" or "气动离合器工具" => "electric_wrench.png", "数显扳手" => "digital_wrench.png", "冲击工具" => "hydraulic_pulse_wrench.png", _ => "" };
                    if (!string.IsNullOrEmpty(input.Image)) uploaded = ToolImages.Save(input.Image, storePath);
                    var image = uploaded ?? (old.ImageFile.Length > 0 ? old.ImageFile : builtinImage.Length > 0 ? "builtin:" + builtinImage : "");
                    writeStore.SaveToolType(old.Name, new ToolTypeRecord { Name = name, ImageFile = image, CreatedAt = old.CreatedAt });
                    uploaded = null;
                }
                else if (input.Action == "image")
                {
                    uploaded = ToolImages.Save(input.Image, storePath);
                    writeStore.SaveToolType(old.Name, new ToolTypeRecord { Name = old.Name, ImageFile = uploaded, CreatedAt = old.CreatedAt });
                    uploaded = null;
                }
                else throw new ArgumentException("操作无效。");
            }
        }
        finally { if (uploaded is not null) { var file = ToolImages.PathFor(uploaded, storePath); if (file is not null && File.Exists(file)) File.Delete(file); } }
    }
}
