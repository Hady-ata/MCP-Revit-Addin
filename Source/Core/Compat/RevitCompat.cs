using System;
using Autodesk.Revit.DB;

namespace MCP.Core.Compat
{
    /// <summary>
    /// Single home for Revit-version differences. Everything else in the code base calls these
    /// helpers instead of sprinkling <c>#if</c> blocks around, so supporting a new Revit year
    /// usually means touching only this file and the .csproj.
    ///
    /// Symbols (defined in MCP.csproj from the build configuration):
    ///   REVIT2022 … REVIT2026            – exact year
    ///   REVIT2024_OR_GREATER etc.         – ranges
    ///   NETFRAMEWORK / NET8_0_OR_GREATER  – runtime (set automatically by the SDK)
    /// </summary>
    public static class RevitCompat
    {
        /// <summary>
        /// ElementId became 64-bit in Revit 2024 (<c>ElementId.Value</c>); <c>IntegerValue</c>
        /// was deprecated in 2024 and removed in 2026.
        /// </summary>
        public static long GetIdValue(this ElementId id)
        {
            if (id == null) return -1;
#if REVIT2024_OR_GREATER
            return id.Value;
#else
            return id.IntegerValue;
#endif
        }

        public static ElementId ToElementId(long value)
        {
#if REVIT2024_OR_GREATER
            return new ElementId(value);
#else
            if (value > int.MaxValue || value < int.MinValue)
                throw new ArgumentOutOfRangeException(nameof(value), "Element id out of range for this Revit version.");
            return new ElementId((int)value);
#endif
        }

        public static ElementId ToElementId(BuiltInCategory category) => new ElementId(category);

        /// <summary>Returns the BuiltInCategory of a category (INVALID for user/sub categories).</summary>
        public static BuiltInCategory GetBuiltInCategory(this Category category)
        {
            if (category == null) return BuiltInCategory.INVALID;
#if REVIT2023_OR_GREATER
            return category.BuiltInCategory;
#else
            var value = category.Id.GetIdValue();
            return Enum.IsDefined(typeof(BuiltInCategory), (int)value) ? (BuiltInCategory)(int)value : BuiltInCategory.INVALID;
#endif
        }

        /// <summary>Runtime description, reported by get_document_info.</summary>
        public static string RuntimeDescription
        {
            get
            {
#if NET8_0_OR_GREATER
                return ".NET " + Environment.Version;
#else
                return ".NET Framework " + Environment.Version;
#endif
            }
        }

        /// <summary>The Revit year this binary was compiled for.</summary>
        public static int CompiledForRevit
        {
            get
            {
#if REVIT2026
                return 2026;
#elif REVIT2025
                return 2025;
#elif REVIT2024
                return 2024;
#elif REVIT2023
                return 2023;
#else
                return 2022;
#endif
            }
        }
    }
}
