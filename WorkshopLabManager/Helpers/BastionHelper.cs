using Azure;
using Azure.Core;
using Azure.ResourceManager.Compute;
using Azure.ResourceManager.Network;
using Azure.ResourceManager.Network.Models;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WorkshopLabManager.Helpers
{
	public static class BastionHelper
	{
		public const string BastionNameSuffix = "-bastion";
		public const string PublicIpNameSuffix = "-bastion-pip";
		private const string SubnetName = "AzureBastionSubnet";
		private const string ManagementEndpoint = "https://management.azure.com";
		private const string NetworkApiVersion = "2026-03-01";

		private static string GetBastionName(string vmName) => $"{vmName}{BastionNameSuffix}";
		private static string GetPublicIpName(string vmName) => $"{vmName}{PublicIpNameSuffix}";

		private static readonly HttpClient _httpClient =
			new HttpClient(new HttpClientHandler
			{
				AllowAutoRedirect = false
			});

		public static async Task<BastionHostResource> EnsureBastionAsync(AttendeeInfo attendee, CancellationToken ct)
		{
			var resourceGroup = Program.Context.TargetResourceGroup;
			var vmName = VirtualMachineHelper.GetVmName(attendee);
			var bastionName = GetBastionName(vmName);
			var vnetName = $"{vmName}-vnet";

			// Verify that the attendee VM exists.
			var vm = await resourceGroup.GetVirtualMachines().GetIfExistsAsync(vmName, cancellationToken: ct);
			if (!vm.HasValue)
			{
				throw new InvalidOperationException($"Attendee VM not found: {vmName}");
			}

			var vnet = (await resourceGroup.GetVirtualNetworks().GetAsync(vnetName, cancellationToken: ct)).Value;
			var bastions = resourceGroup.GetBastionHosts();

			// Discover an existing Bastion deployment.
			var existing = await bastions.GetIfExistsAsync(bastionName, ct);

			if (existing.HasValue)
			{
				var data = existing.Value.Data;

				if (data.SkuName != BastionHostSkuName.Standard ||
					data.EnableShareableLink != true ||
					data.ProvisioningState != NetworkProvisioningState.Succeeded)
				{
					throw new InvalidOperationException($"Existing Bastion {bastionName} is not in the expected configuration.");
				}

				ConsoleHelper.WriteLine($"Reusing existing Bastion: {bastionName}", ConsoleColor.DarkGreen);

				return existing.Value;
			}

			// Ensure the required subnet exists
			var subnet = await EnsureBastionSubnetAsync(vnet, ct);

			// Ensure the required public IP exists
			var pip = await EnsureBastionPublicIpAsync(vmName, vnet, ct);

			// Configure Bastion Standard with Shareable Links
			var bastionData = new BastionHostData
			{
				Location = vnet.Data.Location,
				SkuName = BastionHostSkuName.Standard,
				EnableShareableLink = true,
				ScaleUnits = 2
			};

			bastionData.IPConfigurations.Add(
				new BastionHostIPConfiguration
				{
					Name = "ipconfig1",
					SubnetId = subnet.Id,
					PublicIPAddressId = pip.Id,
					PrivateIPAllocationMethod = NetworkIPAllocationMethod.Dynamic
				});

			ConsoleHelper.WriteLine($"Deploying Bastion Standard: {bastionName}", ConsoleColor.Green);

			// This can take 10 - 15 minutes
			var started = DateTime.Now;
			var operation = await bastions.CreateOrUpdateAsync(WaitUntil.Completed, bastionName, bastionData, ct);
			var elapsed = DateTime.Now.Subtract(started);

			ConsoleHelper.WriteLine($"Created Bastion: {bastionName} in {elapsed}", ConsoleColor.Yellow);

			return operation.Value;
		}

		public static async Task<string> EnsureBastionShareableLinkAsync(AttendeeInfo attendee, CancellationToken ct)
		{
			var resourceGroup = Program.Context.TargetResourceGroup;
			var vmName = VirtualMachineHelper.GetVmName(attendee);

			// Ensure the Bastion infrastructure exists.
			var bastion = await EnsureBastionAsync(attendee, ct);

			// Resolve the actual VM resource ID.
			var vm = (await resourceGroup.GetVirtualMachines()
				.GetAsync(vmName, cancellationToken: ct)).Value;

			var vmId = vm.Id.ToString();

			// Limit the duration of Shareable Link operations.
			// This timeout does not include Bastion deployment.
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);

			timeout.CancelAfter(TimeSpan.FromMinutes(5));

			var linkCt = timeout.Token;

			var requestBody = new
			{
				vms = new[]
				{
					new
					{
						vm = new
						{
							id = vmId
						}
					}
				}
			};

			var getUri = new Uri($"{ManagementEndpoint}{bastion.Id}/getShareableLinks?api-version={NetworkApiVersion}");
			var createUri = new Uri($"{ManagementEndpoint}{bastion.Id}/createShareableLinks?api-version={NetworkApiVersion}");

			// Check whether a Shareable Link already exists.
			ConsoleHelper.WriteLine($"Checking for existing Shareable Link: {vmName}", ConsoleColor.Green);

			var existingJson = await ExecuteManagementRequestAsync(HttpMethod.Post, getUri, requestBody, linkCt, allowMissingShareableLink: true);
			var existingLink = ReadShareableLink(existingJson, vmId);

			if (!string.IsNullOrWhiteSpace(existingLink))
			{
				ConsoleHelper.WriteLine($"Reusing existing Shareable Link: {vmName}", ConsoleColor.DarkGreen);
				return existingLink;
			}

			// Create a new Shareable Link.
			ConsoleHelper.WriteLine($"Creating Shareable Link: {vmName}", ConsoleColor.Green);

			var createdJson = await ExecuteManagementRequestAsync(HttpMethod.Post, createUri, requestBody, linkCt);
			var createdLink = ReadShareableLink(createdJson, vmId);

			// If the asynchronous operation did not return the link, retrieve it explicitly.
			if (string.IsNullOrWhiteSpace(createdLink))
			{
				var retrievedJson = await ExecuteManagementRequestAsync(HttpMethod.Post, getUri, requestBody, linkCt);
				createdLink = ReadShareableLink(retrievedJson, vmId);
			}

			if (string.IsNullOrWhiteSpace(createdLink))
			{
				throw new InvalidOperationException($"Azure did not return a Shareable Link for {vmName}.");
			}

			ConsoleHelper.WriteLine($"Created Shareable Link: {vmName}", ConsoleColor.DarkGreen);

			return createdLink;
		}

		private static async Task<HttpResponseMessage>SendManagementRequestAsync(HttpMethod method, Uri uri, object body, CancellationToken ct)
		{
			// Never send an Azure management token to another host.
			if (uri.Scheme != Uri.UriSchemeHttps
				|| !string.Equals(uri.Host, "management.azure.com", StringComparison.OrdinalIgnoreCase)
				|| !uri.IsDefaultPort)
			{
				throw new InvalidOperationException("Unexpected Azure management endpoint.");
			}

			var tokenContext = new TokenRequestContext([$"{ManagementEndpoint}/.default"]);
			var accessToken = await Program.Context.Credential.GetTokenAsync(tokenContext, ct);

			using var request = new HttpRequestMessage(method, uri);

			request.Headers.Authorization =new AuthenticationHeaderValue("Bearer", accessToken.Token);

			if (body != null)
			{
				request.Content = JsonContent.Create(body);
			}

			return await _httpClient.SendAsync(request, ct);
		}

		private static async Task<string> ExecuteManagementRequestAsync(HttpMethod method, Uri uri, object body, CancellationToken ct, bool allowMissingShareableLink = false)
		{
			while (true)
			{
				using var response = await SendManagementRequestAsync(method, uri, body, ct);

				if (response.StatusCode == HttpStatusCode.Accepted)
				{
					var location = response.Headers.Location;

					if (location == null && method != HttpMethod.Get)
					{
						throw new InvalidOperationException("Azure returned HTTP 202 without a Location header.");
					}

					var retryAfter = response.Headers.RetryAfter;

					var delay = retryAfter?.Delta
						?? (retryAfter?.Date.HasValue == true
							? retryAfter.Date.Value - DateTimeOffset.UtcNow
							: TimeSpan.FromSeconds(5));

					if (delay < TimeSpan.FromSeconds(1))
					{
						delay = TimeSpan.FromSeconds(1);
					}

					if (location != null)
					{
						uri = location.IsAbsoluteUri
							? location
							: new Uri(uri, location);
					}

					// Poll the operation result with GET.
					method = HttpMethod.Get;
					body = null;

					await Task.Delay(delay, ct);

					continue;
				}

				var json = await response.Content.ReadAsStringAsync(ct);

				if (!response.IsSuccessStatusCode)
				{
					if (allowMissingShareableLink && response.StatusCode == HttpStatusCode.BadRequest && IsShareableLinkNotFound(json))
					{
						return null;
					}

					throw new HttpRequestException($"Azure management request failed ({(int)response.StatusCode}): {json}", inner: null, response.StatusCode);
				}

				return json;
			}
		}

		private static bool IsShareableLinkNotFound(string json)
		{
			try
			{
				using var document = JsonDocument.Parse(json);

				var isNotFound =
					document.RootElement.TryGetProperty("error", out var error) &&
					error.TryGetProperty("code", out var code) &&
					code.GetString() == "BastionShareabeLinksNotFound";     // note the typo in the error code is from Azure

				return isNotFound;
			}
			catch (JsonException)
			{
				return false;
			}
		}

		private static string ReadShareableLink(string json, string vmId)
		{
			if (string.IsNullOrWhiteSpace(json))
			{
				return null;
			}

			using var document = JsonDocument.Parse(json);

			var root = document.RootElement;

			if (!root.TryGetProperty("value", out var values))
			{
				return null;
			}

			foreach (var item in values.EnumerateArray())
			{
				if (!item.TryGetProperty("vm", out var vm) || !vm.TryGetProperty("id", out var id))
				{
					continue;
				}

				if (!string.Equals(id.GetString(), vmId, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				if (item.TryGetProperty("bsl", out var bsl))
				{
					var link = bsl.GetString();

					if (!string.IsNullOrWhiteSpace(link))
					{
						if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
						{
							throw new InvalidOperationException("Azure returned an unexpected Shareable Link URL.");
						}

						return link;
					}
				}

				if (item.TryGetProperty("message", out var message))
				{
					ConsoleHelper.WriteLine($"Azure Shareable Link message: {message.GetString()}", ConsoleColor.DarkYellow);
				}
			}

			return null;
		}

		public static async Task DeleteBastionResourcesAsync(string vmName, int counter, CancellationToken ct)
		{
			if (!VirtualMachineHelper.IsAttendeeVm(vmName))
			{
				return;
			}

			var resourceGroup = Program.Context.TargetResourceGroup;
			var bastionName = GetBastionName(vmName);
			var pipName = GetPublicIpName(vmName);

			// Delete Bastion host first.
			try
			{
				var bastion = await resourceGroup.GetBastionHosts().GetIfExistsAsync(bastionName, ct);

				if (bastion.HasValue)
				{
					ConsoleHelper.WriteLine($"   {counter,3}: Deleting Bastion: {bastionName}", ConsoleColor.Green);
					await bastion.Value.DeleteAsync(WaitUntil.Completed, ct);
					ConsoleHelper.WriteLine($"   {counter,3}: Deleted Bastion: {bastionName}", ConsoleColor.DarkGreen);
				}
			}
			catch (RequestFailedException ex) when (ex.Status == 404)
			{
				// Already deleted.
			}

			// Delete Bastion's public IP.
			try
			{
				var pip = await resourceGroup
					.GetPublicIPAddresses()
					.GetIfExistsAsync(pipName, expand: null, cancellationToken: ct);

				if (pip.HasValue)
				{
					await pip.Value.DeleteAsync(WaitUntil.Completed, ct);

					ConsoleHelper.WriteLine($"   {counter,3}: Deleted Bastion public IP: {pipName}", ConsoleColor.DarkGreen);
				}
			}
			catch (RequestFailedException ex) when (ex.Status == 404)
			{
				// Already deleted.
			}
		}

		private static async Task<SubnetResource> EnsureBastionSubnetAsync(VirtualNetworkResource vnet, CancellationToken ct)
		{
			var subnets = vnet.GetSubnets();

			var existing = await subnets.GetIfExistsAsync(SubnetName, cancellationToken: ct);

			if (existing.HasValue)
			{
				ConsoleHelper.WriteLine($"Reusing existing subnet: {SubnetName}", ConsoleColor.DarkGreen);
				return existing.Value;
			}

			// Workshop Lab Manager creates one /16 per attendee VNet.
			var vnetPrefix = vnet.Data.AddressPrefixes.Single();
			var network = IPNetwork.Parse(vnetPrefix);

			if (network.PrefixLength != 16 ||
				network.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
			{
				throw new InvalidOperationException($"Unexpected VNet address space: {vnetPrefix}");
			}

			// Use the first /26 within the existing /16.
			var bastionPrefix = $"{network.BaseAddress}/26";

			var subnetData = new SubnetData
			{
				AddressPrefix = bastionPrefix
			};

			ConsoleHelper.WriteLine($"Creating subnet: {SubnetName} ({bastionPrefix})", ConsoleColor.Green);
			var operation = await subnets.CreateOrUpdateAsync(WaitUntil.Completed, SubnetName, subnetData, ct);
			ConsoleHelper.WriteLine($"Created subnet: {SubnetName} ({bastionPrefix})", ConsoleColor.DarkGreen);

			return operation.Value;
		}

		private static async Task<PublicIPAddressResource> EnsureBastionPublicIpAsync(string vmName, VirtualNetworkResource vnet, CancellationToken ct)
		{
			var resourceGroup = Program.Context.TargetResourceGroup;
			var pips = resourceGroup.GetPublicIPAddresses();
			var pipName = GetPublicIpName(vmName);
			
			var existing = await pips.GetIfExistsAsync(pipName, cancellationToken: ct);

			if (existing.HasValue)
			{
				ConsoleHelper.WriteLine($"Reusing existing public IP: {pipName}", ConsoleColor.DarkGreen);
				return existing.Value;
			}

			var data = new PublicIPAddressData
			{
				Location = vnet.Data.Location,
				Sku = new PublicIPAddressSku
				{
					Name = PublicIPAddressSkuName.Standard
				},
				PublicIPAllocationMethod = NetworkIPAllocationMethod.Static
			};

			ConsoleHelper.WriteLine($"Creating Bastion public IP: {pipName}", ConsoleColor.Green);
			var operation = await pips.CreateOrUpdateAsync(WaitUntil.Completed, pipName, data, ct);
			ConsoleHelper.WriteLine($"Created Bastion public IP: {pipName}", ConsoleColor.DarkGreen);

			return operation.Value;
		}

	}
}
