// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// A host whose hypervisor is Proxmox-shaped: templates are template VMs, not disk files, and a VM the
/// hypervisor doesn't hold loads as a VM with no id.
/// </summary>
public class ProxmoxFactory : TopoMojoAppFactory
{
    public ProxmoxFactory() : base(HypervisorFlavor.Proxmox)
    {
    }
}
