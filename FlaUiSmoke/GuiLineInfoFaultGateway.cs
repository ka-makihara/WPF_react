using System.IO;
using System.Xml.Linq;

namespace WpfApp1_cmd.Services;

internal sealed class GuiLineInfoFaultGateway(ILcuLineInfoGateway inner, string controlPath) : ILcuLineInfoGateway
{
	public async Task<string> GetLinesAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (!File.Exists(controlPath))
			return await inner.GetLinesAsync(cancellationToken);
		string mode = File.ReadAllText(controlPath);
		if (mode == "line-info-unsupported-machine")
		{
			string response = await inner.GetLinesAsync(cancellationToken);
			XDocument document = XDocument.Parse(response);
			XElement[] machineTypes = document.Descendants("machine")
				.Where(machine => machine.Element("machineName")?.Value == "Machine_1")
				.Select(machine => machine.Element("machineType")
					?? throw new InvalidDataException("A machine type is missing from line information."))
				.ToArray();
			foreach (XElement machineType in machineTypes)
				machineType.Value = "UnsupportedGuiTest";
			if (machineTypes.Length > 0)
			{
				File.WriteAllText(controlPath + ".applied", mode);
				return document.ToString(SaveOptions.DisableFormatting);
			}
			return response;
		}
		if (mode is not ("line-info-failure" or "line-info-invalid-xml"))
			throw new InvalidDataException("Invalid GUI line-information fault control.");
		File.Move(controlPath, controlPath + ".applied");
		return mode == "line-info-failure" ? "errorCode" : "<invalid";
	}
}
