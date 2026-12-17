using System;
using System.Threading;
using System.Threading.Tasks;
using WorkshopLabManager.Helpers;

namespace WorkshopLabManager.Managers
{
	public static class BastionManager
	{
		public static async Task EnableBastionForAttendee(string attendeeName)
		{
			if (string.IsNullOrWhiteSpace(attendeeName))
			{
				ConsoleHelper.WriteLine("An attendee name is required. Usage: B <attendee name>", ConsoleColor.Red);
				return;
			}

			var attendee = new AttendeeInfo(attendeeName.Trim());
			var vmName = VirtualMachineHelper.GetVmName(attendee);

			ConsoleHelper.WriteLine();
			ConsoleHelper.WriteLine($"Attendee:        {attendee.AttendeeName}");
			ConsoleHelper.WriteLine($"Virtual machine: {vmName}");
			ConsoleHelper.WriteLine("Bastion SKU:     Standard");
			ConsoleHelper.WriteLine();
			ConsoleHelper.WriteLine("Bastion Standard incurs hourly charges until deleted.", ConsoleColor.Yellow);

			if (!ConsoleHelper.ConfirmYesNo($"Enable or retrieve Bastion access for {attendee.AttendeeName}"))
			{
				return;
			}

			var started = DateTime.Now;

			try
			{
				var url = await BastionHelper.EnsureBastionShareableLinkAsync(attendee, CancellationToken.None);

				var elapsed = DateTime.Now.Subtract(started);

				ConsoleHelper.WriteLine();
				ConsoleHelper.WriteLine($"Bastion access is ready for {attendee.AttendeeName} in {elapsed}", ConsoleColor.Green);
				ConsoleHelper.WriteLine();
				ConsoleHelper.WriteLine("Browser connection URL:", ConsoleColor.White);
				ConsoleHelper.WriteLine(url, ConsoleColor.Cyan);
				ConsoleHelper.WriteLine();
				ConsoleHelper.WriteLine("Open the URL in a supported browser and sign in using the existing VM credentials.");
				ConsoleHelper.WriteLine("An Azure account is not required for the attendee.");
			}
			catch (Exception ex)
			{
				ConsoleHelper.WriteLine();
				ConsoleHelper.WriteLine($"Error enabling Bastion for {attendee.AttendeeName}: {ex.Message}", ConsoleColor.Red);
				ConsoleHelper.WriteLine("Some Bastion resources may have been provisioned. Check Azure before retrying.", ConsoleColor.Yellow);
			}
		}

	}
}
