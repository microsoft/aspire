// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Producer;

internal sealed record OrderPlaced(string OrderId, string Product, int Quantity);