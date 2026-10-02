using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using static Ceras.SourceGenerator.TypeHelpers;
using static Ceras.SourceGenerator.MemberExplorer;

namespace Ceras.SourceGenerator
{
    internal static class DiscoveryEngine
    {
        public static Dictionary<INamedTypeSymbol, TypeDiscoveryResult> DiscoverAllTypes(
            SourceProductionContext context,
            Compilation compilation,
            ImmutableArray<INamedTypeSymbol> types,
            AttributeBag attrs,
            INamedTypeSymbol? excludeFromDiscoveryAttr,
            List<string> blacklistPatterns,
            Dictionary<INamedTypeSymbol, List<SerializedMember>>? memberCache = null,
            List<Diagnostic>? diagnosticSink = null)
        {
            var results = new Dictionary<INamedTypeSymbol, TypeDiscoveryResult>(SymbolEqualityComparer.Default);
            var queue = new Queue<INamedTypeSymbol>();

            // The subtype index, built once (see BuildSubtypeIndex): every concrete
            // type of this compilation's own source assembly, registered under each
            // base type and each interface it implements. Answering "which types
            // implement X" is a lookup here, which is what replaces the old
            // per-discovered-type scan over every type in the compilation.
            var subtypeIndex = BuildSubtypeIndex(compilation, types, excludeFromDiscoveryAttr, blacklistPatterns);

            // 1. Initial roots from [CerasSerializable]
            var initialRoots = new HashSet<INamedTypeSymbol>(types, SymbolEqualityComparer.Default);
            foreach (var t in types)
            {
                if (results.ContainsKey(t)) continue;

                // For initial roots, we ignore the blacklist! 
                // If the user explicitly asks for Vector3, they should get it,
                // even if "Godot.*" is blacklisted.

                var result = new TypeDiscoveryResult(t, null);
                results[t] = result;
                queue.Enqueue(t);
            }

            // 2. Recursive propagation through the graph
            while (queue.Count > 0)
            {
                var currentType = queue.Dequeue();
                var currentResult = results[currentType];

                // Stop at object
                if (currentType.SpecialType == SpecialType.System_Object) continue;

                bool isInstantiable = !currentType.IsAbstract && currentType.TypeKind != TypeKind.Interface;

                // Always explore generic arguments of a constructed/known type so the closed set is
                // complete even when the type itself is a well-known generic (e.g. List<KnownItem>
                // declared via [CerasKnownType<List<KnownItem>>]).
                if (currentType.IsGenericType)
                {
                    foreach (var arg in currentType.TypeArguments)
                        ExploreType(arg, currentType, currentResult.DiscoveryPath);
                }

                if (isInstantiable)
                {
                    // Skip types we shouldn't explore further (primitives, well-knowns)
                    if (!IsWellKnownType(currentType, attrs))
                    {
                        // Discover members of current type. A shared cache (and diagnostic sink) is
                        // used across the discovery, fail-early, and emission passes so member
                        // diagnostics are reported exactly once per build.
                        List<SerializedMember> members;
                        if (memberCache != null && memberCache.TryGetValue(currentType, out var cachedMembers))
                        {
                            members = cachedMembers;
                        }
                        else
                        {
                            members = DiscoverMembers(context, currentType, attrs, blacklistPatterns, diagnosticSink);
                            memberCache?.Add(currentType, members);
                        }

                        foreach (var m in members)
                        {
                            ExploreType(m.Type, currentType, currentResult.DiscoveryPath);
                        }
                    }
                }

                // SUBTYPE DISCOVERY
                // If it's something we should find subtypes for (interfaces, abstract classes, or polymorphic classes)
                // We only care about subtypes if it's not sealed and not a primitive/well-known
                if (!currentType.IsSealed && currentType.TypeKind != TypeKind.Enum && !IsWellKnownType(currentType, attrs))
                {
                    // The index holds only this compilation's own types, in the order
                    // the old scan had them, so the discovery order (and the
                    // DiscoveryPath a subtype gets) is unchanged; it just no longer
                    // finds subtypes declared in referenced assemblies.
                    if (subtypeIndex.TryGetValue(currentType, out var implementations))
                    {
                        foreach (var candidate in implementations)
                        {
                            // The one state-dependent filter: everything else (abstract/interface,
                            // accessibility, [ExcludeFromDiscovery], the blacklist with explicit
                            // roots winning) was already applied when the index was built.
                            if (results.ContainsKey(candidate)) continue;

                            var parentPath = currentResult.DiscoveryPath;
                            var path = (parentPath == null) ? $"Implementation of {currentType.Name}" : $"{parentPath} -> Implementation of {currentType.Name}";

                            var result = new TypeDiscoveryResult(candidate, path);
                            results[candidate] = result;
                            queue.Enqueue(candidate);
                        }
                    }
                }
            }

            void ExploreType(ITypeSymbol type, INamedTypeSymbol parent, string? parentPath)
            {
                if (HasAttribute(type, attrs.Exclude)) return;

                if (IsBanned(type)) return;

                // Unwrap arrays and collections
                if (type is IArrayTypeSymbol arr)
                {
                    ExploreType(arr.ElementType, parent, parentPath);
                    return;
                }

                if (type is INamedTypeSymbol named)
                {
                    // Skip Nullable<T> - handled by built-in resolver
                    if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return;

                    if (named.IsGenericType)
                    {
                        foreach (var arg in named.TypeArguments)
                            ExploreType(arg, parent, parentPath);
                        
                        // We also need the generic definition itself if it's a concrete user type?
                        // Usually no, we only care about closed types.
                    }

                    if (named.TypeKind == TypeKind.Class || named.TypeKind == TypeKind.Struct || named.TypeKind == TypeKind.Interface || named.TypeKind == TypeKind.Enum)
                    {
                        // Stop at object
                        if (named.SpecialType == SpecialType.System_Object) return;

                        // Stop at primitives
                        if (IsFastPrimitive(named)) return;

                        // Stop at System types (Collections, etc) - they should use built-in resolvers
                        if (IsWellKnownType(named, attrs)) return;

                        // Check if we already have it
                        if (results.ContainsKey(named)) return;

                        // Check blacklist
                        // Explicit roots always win over blacklist
                        if (!initialRoots.Contains(named) && MatchesBlacklist(named, blacklistPatterns)) return;

                        // Add to graph!
                        var newPath = (parentPath == null) ? $"Referenced by {parent.Name}" : $"{parentPath} -> {parent.Name}";
                        var result = new TypeDiscoveryResult(named, newPath);
                        results[named] = result;
                        queue.Enqueue(named);
                    }
                }
            }

            return results;
        }

        static IEnumerable<INamedTypeSymbol> GetAllNamedTypes(INamespaceOrTypeSymbol root)
        {
            foreach (var member in root.GetMembers())
            {
                if (member is INamedTypeSymbol type)
                {
                    yield return type;
                    foreach (var nested in GetAllNamedTypes(type)) yield return nested;
                }
                else if (member is INamespaceSymbol ns)
                {
                    foreach (var t in GetAllNamedTypes(ns)) yield return t;
                }
            }
        }

        /// <summary>
        /// The subtype index: every concrete, discoverable type of the compilation's
        /// own source assembly, registered under each type in its base chain and each
        /// interface it implements. A lookup for a discovered type answers "which
        /// instantiable types of this assembly implement or inherit it" - the question
        /// the subtype propagation asks for every non-sealed discovered type.
        /// <para>
        /// Only the source assembly's own types are registered: a derived type
        /// declared in a referenced assembly (the BCL, an engine assembly, ...) is no
        /// longer discovered automatically. Its owner has to declare it -
        /// <c>[assembly: CerasKnownType&lt;...&gt;]</c> in the compilation that owns
        /// the context, or a <c>[CerasContext]</c> root of its own - which is what
        /// keeps the discovered set a fact about this compilation's sources.
        /// </para>
        /// <para>
        /// The walk is over the whole compilation's namespace tree - the same walk, in
        /// the same order, the candidate scan always was - because Roslyn orders a
        /// merged namespace's members differently from a single assembly's own
        /// namespace, so walking the source assembly's tree alone would change the
        /// relative order of this assembly's types, and with it the discovery order
        /// and the <see cref="TypeDiscoveryResult.DiscoveryPath"/> text a subtype
        /// gets. Referenced-assembly types are visited (once) and skipped; the pass
        /// is what turns the old O(discovered x allTypes x hierarchy depth) scan into
        /// one pass plus O(1) lookups.
        /// </para>
        /// <para>
        /// The candidate filters the scan applied per discovered type are applied once
        /// here instead: an abstract or interface type has no instances to write
        /// through a polymorphic slot, a private/protected nested type cannot be
        /// constructed by a generated formatter, <c>[ExcludeFromDiscovery]</c> and the
        /// blacklist opt a type out, and an explicit root wins over the blacklist. The
        /// remaining filter - "not already discovered" - depends on the discovery state
        /// and stays at the lookup site.
        /// </para>
        /// <para>
        /// Registration is under the exact symbols <c>ImplementsOrInherits</c> compared:
        /// base chain and <c>AllInterfaces</c> hold <em>constructed</em> symbols, and
        /// <c>SymbolEqualityComparer</c> compares those with their type arguments - a
        /// candidate <c>Derived : Base&lt;int&gt;</c> answers a lookup for
        /// <c>Base&lt;int&gt;</c> and not for the open definition <c>Base&lt;T&gt;</c>,
        /// exactly as the scan did. Registering a type under itself mirrors the scan's
        /// first comparison too; it is always filtered out by the already-discovered
        /// check at the lookup site (the looked-up type is itself discovered).
        /// </para>
        /// </summary>
        static Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> BuildSubtypeIndex(
            Compilation compilation,
            ImmutableArray<INamedTypeSymbol> roots,
            INamedTypeSymbol? excludeFromDiscoveryAttr,
            List<string> blacklistPatterns)
        {
            var index = new Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
            var initialRoots = new HashSet<INamedTypeSymbol>(roots, SymbolEqualityComparer.Default);

            foreach (var candidate in GetAllNamedTypes(compilation.GlobalNamespace))
            {
                // The candidate filters are the same on both sides: an abstract
                // or interface type has no instances to write through a
                // polymorphic slot, a private/protected nested type cannot be
                // constructed by a generated formatter, [ExcludeFromDiscovery]
                // and the blacklist opt a type out, and an explicit root wins
                // over the blacklist.
                if (candidate.IsAbstract || candidate.TypeKind == TypeKind.Interface) continue;
                if (candidate.DeclaredAccessibility == Accessibility.Private || candidate.DeclaredAccessibility == Accessibility.Protected) continue;
                if (excludeFromDiscoveryAttr != null && HasAttribute(candidate, excludeFromDiscoveryAttr)) continue;

                // Explicit roots always win over blacklist
                if (!initialRoots.Contains(candidate) && MatchesBlacklist(candidate, blacklistPatterns)) continue;

                if (candidate.ContainingAssembly == compilation.Assembly)
                {
                    Add(index, candidate, candidate);
                    for (var baseType = candidate.BaseType; baseType != null; baseType = baseType.BaseType)
                        Add(index, baseType, candidate);
                    foreach (var iface in candidate.AllInterfaces)
                        Add(index, iface, candidate);
                }
            }

            void Add(Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> into, INamedTypeSymbol key, INamedTypeSymbol candidate)
            {
                if (!into.TryGetValue(key, out var implementations))
                    into[key] = implementations = new List<INamedTypeSymbol>();
                implementations.Add(candidate);
            }

            return index;
        }

        static bool MatchesBlacklist(INamedTypeSymbol type, List<string> blacklistPatterns)
        {
            var cur = type;
            while (cur != null)
            {
                string fqn = cur.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");
                foreach (var p in blacklistPatterns)
                {
                    if (p.EndsWith("*")) { if (fqn.StartsWith(p.Substring(0, p.Length - 1))) return true; }
                    else if (fqn == p) return true;
                }
                cur = cur.BaseType;
            }
            return false;
        }
    }
}
