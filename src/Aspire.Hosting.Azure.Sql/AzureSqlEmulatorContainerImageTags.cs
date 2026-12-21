// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Azure;

internal static class AzureSqlEmulatorContainerImageTags
{
    public const string Registry = "mcr.microsoft.com";

    public const string Image = "mssql/azure-sql-db-server";

    // The public preview currently publishes only the mutable latest tag.
    // https://learn.microsoft.com/azure/azure-sql/database/azure-sql-database-container-quickstart
    public const string Tag = "latest";
}
