// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using TopoMojo.Api.Extensions;

namespace TopoMojo.Api.Data.Extensions
{
    public static class GamespaceExtensions
    {
        public static bool IsTemplateVisible(this Gamespace gamespace, string name)
        {
            return (!gamespace.FindTemplate(name)?.IsHidden) ?? false;
        }

        /// <summary>
        /// The workspace template a gamespace VM was deployed from, or null.
        /// </summary>
        /// <remarks>
        /// A vm could be a replica, denoted by `_1` or some number, or a variant-vm, with `_v1` removed at
        /// deploy, so check name, name-with-variant-suffix, name-without-replica-suffix and
        /// name-without-replica-suffix-with-variant-suffix.
        /// </remarks>
        public static Template FindTemplate(this Gamespace gamespace, string name)
        {
            name = name.Untagged();

            var tmpl = FindByName(gamespace, name);

            int replica = name.LastIndexOf('_');

            if (tmpl == null && replica > 0)
                tmpl = FindByName(gamespace, name[..replica]);

            return tmpl;
        }

        /// <summary>The name a template's VMs carry: its name without its variant suffix.</summary>
        public static string DeployedName(this Template template)
        {
            return template.Variant > 0 && template.Name.EndsWith($"_v{template.Variant}")
                ? template.Name[..template.Name.LastIndexOf('_')]
                : template.Name;
        }

        /// <remarks>A gamespace whose workspace was deleted has no templates.</remarks>
        private static Template FindByName(Gamespace gamespace, string name)
        {
            var templates = gamespace.Workspace?.Templates ?? [];

            return templates
                .Where(t => t.Name == name)
                .FirstOrDefault()
                ?? templates
                    .Where(t => t.Name == $"{name}_v{gamespace.Variant + 1}")
                    .FirstOrDefault();
        }

    }
}
