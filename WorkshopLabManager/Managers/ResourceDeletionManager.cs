using Azure;
using Azure.ResourceManager.Compute;
using Azure.ResourceManager.EventHubs;
using Azure.ResourceManager.Network;
using Azure.ResourceManager.Sql;
using Azure.ResourceManager.Storage;
using WorkshopLabManager.Helpers;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;


namespace WorkshopLabManager.Managers
{
	public static class ResourceDeletionManager
	{
		public const int MaxDop = 20;  // Too large a number can result in diminishing returns, Azure rate limiting, and/or throttling with 429 (too many requests) errors

		public static async Task DeleteResources(string attendeeName = null)
		{
			var attendee = attendeeName == null ? null : new AttendeeInfo(attendeeName);

			var attendeeVmNames = await GetAttendeeVmNames(attendee);
			var sqlDatabaseServers = await GetSqlDatabaseServers(attendee);
			var eventHubNamespaces = await GetEventHubNamespaces(attendee);
			var storageAccounts = await GetStorageAccounts(attendee);
			var vmEnvironmentCount = attendeeVmNames.Length;

			var totalDeletes = vmEnvironmentCount + sqlDatabaseServers.Length + eventHubNamespaces.Length + storageAccounts.Length;
			if (totalDeletes == 0)
			{
				ConsoleHelper.WriteLine("Nothing to delete.");
				return;
			}

			ConsoleHelper.WriteLine();
			ConsoleHelper.WriteLine($"Deletion targets ({totalDeletes}):");
			ConsoleHelper.WriteLine($" - VMs/Bastion environments:  {vmEnvironmentCount,3}");
			ConsoleHelper.WriteLine($" - SQL database servers:      {sqlDatabaseServers.Length,3}");
			ConsoleHelper.WriteLine($" - Event hub namespaces:      {eventHubNamespaces.Length,3}");
			ConsoleHelper.WriteLine($" - Storage accounts:          {storageAccounts.Length,3}");
			ConsoleHelper.WriteLine();

			if (!ConsoleHelper.ConfirmYesNo($"Are you sure you want to delete all {totalDeletes} deletion target(s)"))
			{
				return;
			}

			var operationCounter = 0;
			var sqlDatabaseServersDeletedCount = 0;
			var eventHubNamespacesDeletedCount = 0;
			var storageAccountsDeletedCount = 0;

			var options = new ParallelOptions { MaxDegreeOfParallelism = MaxDop };
			var started = DateTime.Now;

			var virtualMachineTask = Parallel.ForEachAsync(attendeeVmNames, options, async (vmName, ct) =>
				{
					var current = Interlocked.Increment(ref operationCounter);
					try
					{
						await VirtualMachineHelper.DeleteVirtualMachine(vmName, current, ct);
					}
					catch (Exception ex)
					{
						ConsoleHelper.WriteLine($"{current,3}: Error deleting VM/Bastion environment {vmName}: {ex.Message}", ConsoleColor.Red);
					}
				});

			var sqlDatabaseTask = Parallel.ForEachAsync(sqlDatabaseServers, options, async (sqlDatabaseServer, cancellationToken) =>
			{
				var current = Interlocked.Increment(ref operationCounter);
				var name = sqlDatabaseServer.Data.Name;

				try
				{
					ConsoleHelper.WriteLine($"{current,3}: Deleting SQL database server: {name}", ConsoleColor.Green);
					await sqlDatabaseServer.DeleteAsync(WaitUntil.Completed, cancellationToken);
					Interlocked.Increment(ref sqlDatabaseServersDeletedCount);
				}
				catch (Exception ex)
				{
					ConsoleHelper.WriteLine($"{current,3}: Error deleting SQL database server {name}: {ex.Message}", ConsoleColor.Red);
				}
			});

			var eventHubTask = Parallel.ForEachAsync(eventHubNamespaces, options, async (eventHubNamespace, cancellationToken) =>
			{
				var current = Interlocked.Increment(ref operationCounter);
				var name = eventHubNamespace.Data.Name;

				try
				{
					ConsoleHelper.WriteLine($"{current,3}: Deleting event hub namespace: {name}", ConsoleColor.Green);
					await eventHubNamespace.DeleteAsync(WaitUntil.Completed, cancellationToken);
					Interlocked.Increment(ref eventHubNamespacesDeletedCount);
				}
				catch (Exception ex)
				{
					ConsoleHelper.WriteLine($"{current,3}: Error deleting event hub namespace {name}: {ex.Message}", ConsoleColor.Red);
				}
			});

			var storageAccountTask = Parallel.ForEachAsync(storageAccounts, options, async (storageAccount, cancellationToken) =>
			{
				var current = Interlocked.Increment(ref operationCounter);
				var name = storageAccount.Data.Name;

				try
				{
					ConsoleHelper.WriteLine($"{current,3}: Deleting storage account: {name}", ConsoleColor.Green);
					await storageAccount.DeleteAsync(WaitUntil.Completed, cancellationToken);
					Interlocked.Increment(ref storageAccountsDeletedCount);
				}
				catch (Exception ex)
				{
					ConsoleHelper.WriteLine($"{current,3}: Error deleting storage account {name}: {ex.Message}", ConsoleColor.Red);
				}
			});

			await Task.WhenAll(sqlDatabaseTask, eventHubTask, storageAccountTask, virtualMachineTask);

			Console.ResetColor();

			var elapsed = DateTime.Now.Subtract(started);
			ConsoleHelper.WriteLine();
			ConsoleHelper.WriteLine($"Processed {totalDeletes} deletion target(s) in {elapsed}");
		}

		//private static async Task<int> GetVirtualMachineCount(AttendeeInfo attendee)
		//{
		//	var vmCount = 0;
		//	await foreach (var vm in Program.Context.TargetResourceGroup.GetVirtualMachines().GetAllAsync())
		//	{
		//		var vmName = vm.Data.Name;
		//		if (VirtualMachineHelper.IsAttendeeVm(vmName) && (attendee == null || vmName == VirtualMachineHelper.GetVmName(attendee)))
		//		{
		//			vmCount++;
		//		}
		//	}

		//	return vmCount;
		//}

		private static async Task<string[]> GetAttendeeVmNames(AttendeeInfo attendee)
		{
			var resourceGroup = Program.Context.TargetResourceGroup;
			var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var targetVmName = attendee == null ? null : VirtualMachineHelper.GetVmName(attendee);

			void AddVmName(string vmName)
			{
				if (VirtualMachineHelper.IsAttendeeVm(vmName) &&
					(targetVmName == null || string.Equals(vmName, targetVmName, StringComparison.OrdinalIgnoreCase)))
				{
					names.Add(vmName);
				}
			}

			// Discover existing attendee VMs.
			await foreach (var vm in resourceGroup.GetVirtualMachines().GetAllAsync())
			{
				AddVmName(vm.Data.Name);
			}

			// Discover Bastion hosts, including orphaned hosts.
			await foreach (var bastion in resourceGroup.GetBastionHosts().GetAllAsync())
			{
				var name = bastion.Data.Name;
				var suffix = BastionHelper.BastionNameSuffix;

				if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
				{
					AddVmName(name[..^suffix.Length]);
				}
			}

			// Discover orphaned Bastion public IP addresses.
			await foreach (var pip in resourceGroup.GetPublicIPAddresses().GetAllAsync())
			{
				var name = pip.Data.Name;
				var suffix = BastionHelper.PublicIpNameSuffix;

				if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
				{
					AddVmName(name[..^suffix.Length]);
				}
			}

			var result = new string[names.Count];
			names.CopyTo(result);

			return result;
		}

		private static async Task<SqlServerResource[]> GetSqlDatabaseServers(AttendeeInfo attendee)
		{
			var list = new List<SqlServerResource>();

			await foreach (var resource in Program.Context.TargetResourceGroup.GetSqlServers().GetAllAsync())
			{
				if (attendee == null)
				{
					list.Add(resource);
				}
				else
				{
					var targetName = $"{Program.Context.AppConfig.SqlDatabase.ServerNamePrefix}-{attendee.AttendeeNameIdentifier}";
					if (resource.Data.Name == targetName)
					{
						list.Add(resource);
					}
				}
			}

			return list.ToArray();
		}

		private static async Task<EventHubsNamespaceResource[]> GetEventHubNamespaces(AttendeeInfo attendee)
		{
			var list = new List<EventHubsNamespaceResource>();

			await foreach (var resource in Program.Context.TargetResourceGroup.GetEventHubsNamespaces().GetAllAsync())
			{
				if (attendee == null)
				{
					list.Add(resource);
				}
				else
				{
					var targetName = $"{Program.Context.AppConfig.EventHub.NamespaceNamePrefix}-{attendee.AttendeeNameIdentifier}";
					if (resource.Data.Name == targetName)
					{
						list.Add(resource);
					}
				}
			}

			return list.ToArray();
		}

		private static async Task<StorageAccountResource[]> GetStorageAccounts(AttendeeInfo attendee)
		{
			var list = new List<StorageAccountResource>();

			await foreach (var resource in Program.Context.TargetResourceGroup.GetStorageAccounts().GetAllAsync())
			{
				if (attendee == null)
				{
					list.Add(resource);
				}
				else
				{
					var targetName = StorageAccountHelper.BuildStorageAccountName(attendee.AttendeeNameIdentifier);
					if (resource.Data.Name == targetName)
					{
						list.Add(resource);
					}
				}
			}

			return list.ToArray();
		}

	}
}
