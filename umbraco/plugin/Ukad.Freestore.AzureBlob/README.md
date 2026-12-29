# Freestore for Umbraco: Azure Blob Storage photos

Adds **Azure Blob Storage** as a photo provider to [Freestore for Umbraco](https://www.nuget.org/packages/Ukad.Freestore) (`Ukad.Freestore`). With it, product editors can browse a blob container from the product editor and upload product photos to it, instead of using the Umbraco media library.

You only need this package if you want product photos in Azure. `Ukad.Freestore` works without it and does not bring in the Azure SDK.

## Install

```bash
dotnet add package Ukad.Freestore.AzureBlob
```

Install it next to `Ukad.Freestore` and restart the site. There is nothing to register in code. The add-on has its own version numbers and is released only when it changes; it works with every `Ukad.Freestore` version its package dependency allows, and NuGet picks one for you.

## Configure

1. Go to **Settings → Freestore Settings → Photo Provider**.
2. Choose **Azure Blob Storage**.
3. Enter the storage account's **connection string** and the **container name**.
4. Click **Test Connection**, then **Save Settings**.

The container must allow **public read access for blobs**: picked photos are stored as their blob URLs, and the website loads them from there.

The connection string is encrypted with ASP.NET Core Data Protection and never sent back to the browser. If your hosting doesn't persist the Data Protection key ring (containers, or load-balanced servers without shared keys), the saved connection string can't be read after a restart and has to be entered again.

The connection test and every storage call refuse link-local and cloud metadata addresses (such as `169.254.169.254`), including when the connection string points `BlobEndpoint` there.

## Uninstall

Before removing the package, set the provider to **None** and save. If you remove it first, the Photo Provider tab shows the saved provider as not installed, and the product editor hides the photo browser until you choose None or install the package again. Photos already picked keep their blob URLs.

## License

Apache 2.0. Source: [github.com/ukad-group/ukad-umbraco-freestore-plugin](https://github.com/ukad-group/ukad-umbraco-freestore-plugin).
