using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace HarmonyLib
{
	/// Name lookup for the slow half of <see cref="AccessTools.TypeByName"/> without Assembly.GetTypes().
	/// On Mono, GetTypes() loads every class of every assembly, which cost seconds per game launch.
	/// Names are read from each assembly file's TypeDef table; only matching types get loaded.
	/// Results equal a scan of AccessTools.AllTypes(): same assembly order, TypeDef row order (Mono's GetTypes order),
	/// and types that fail to load are skipped.
	///
	static class TypeNameIndex
	{
		sealed class Index
		{
			internal Module module;
			// Name -> TypeDef tokens in row order.
			internal Dictionary<string, List<int>> byName;
			// Namespace-qualified name of top-level types -> tokens.
			internal Dictionary<string, List<int>> byFullName;
			internal HashSet<int> nested;
			// Used instead when there is no file to read (byte-loaded or dynamic assemblies) or it doesn't match.
			internal Type[] types;
		}

		static readonly Dictionary<Assembly, Index> indexes = [];
		static readonly object locker = new();

		internal static Type Find(string name)
		{
			// Escaped names (Mono escapes special characters in FullName) take the plain scan.
			if (name.IndexOf('\\') >= 0)
			{
				var allTypes = AccessTools.AllTypes().ToArray();
				return allTypes.FirstOrDefault(t => t.FullName == name) ?? allTypes.FirstOrDefault(t => t.Name == name);
			}

			var assemblies = AccessTools.AllAssemblies().ToArray();
			foreach (var assembly in assemblies)
			{
				var type = Find(assembly, name, true);
				if (type is not null) return type;
			}
			foreach (var assembly in assemblies)
			{
				var type = Find(assembly, name, false);
				if (type is not null) return type;
			}
			return null;
		}

		static Type Find(Assembly assembly, string name, bool fullName)
		{
			var index = GetIndex(assembly);
			if (index.types is not null)
				return index.types.FirstOrDefault(t => (fullName ? t.FullName : t.Name) == name);

			var tokens = new List<int>();
			string nestedName = null;
			if (fullName)
			{
				if (index.byFullName.TryGetValue(name, out var topLevel))
					tokens.AddRange(topLevel);
				var plus = name.LastIndexOf('+');
				if (plus > 0 && index.byName.TryGetValue(nestedName = name.Substring(plus + 1), out var candidates))
					tokens.AddRange(candidates.Where(index.nested.Contains));
				tokens.Sort();
			}
			else if (index.byName.TryGetValue(name, out var candidates))
				tokens = candidates;

			foreach (var token in tokens)
			{
				Type type;
				try
				{
					type = index.module.ResolveType(token);
				}
				catch (Exception)
				{
					continue;
				}
				if ((fullName ? type.FullName : type.Name) == name)
					return type;
				// A nested type with the right name can still sit in another enclosing type.
				if (fullName && type.Name == nestedName && index.nested.Contains(token))
					continue;
				// Otherwise the file no longer matches the loaded image.
				lock (locker)
					index.types = AccessTools.GetTypesFromAssembly(assembly);
				return Find(assembly, name, fullName);
			}
			return null;
		}

		static Index GetIndex(Assembly assembly)
		{
			lock (locker)
			{
				if (indexes.TryGetValue(assembly, out var index))
					return index;

				// Dynamic assemblies can still gain types, so they are scanned every time like before.
				if (assembly is AssemblyBuilder || assembly.ManifestModule is ModuleBuilder)
					return new Index { types = AccessTools.GetTypesFromAssembly(assembly) };

				index = new Index { module = assembly.ManifestModule };
				string location = null;
				try
				{
					location = assembly.Location;
				}
				catch (NotSupportedException)
				{
				}
				if (string.IsNullOrEmpty(location) || assembly.GetModules().Length != 1 || Read(location, index) is false)
				{
					index.types = GetTypes(assembly, out var complete);
					// A type may fail to load only until its dependency shows up, so partial results aren't kept.
					if (complete is false)
						return index;
				}
				indexes[assembly] = index;
				return index;
			}
		}

		static Type[] GetTypes(Assembly assembly, out bool complete)
		{
			try
			{
				complete = true;
				return assembly.GetTypes();
			}
			catch (ReflectionTypeLoadException ex)
			{
				complete = false;
				return [.. ex.Types.Where(type => type is not null)];
			}
		}

		static void Add(Dictionary<string, List<int>> map, string key, int token)
		{
			if (map.TryGetValue(key, out var list) is false)
				map[key] = list = [];
			list.Add(token);
		}

		// Reads the TypeDef table (ECMA-335 II.22.37) of a single-module assembly.
		static bool Read(string path, Index index)
		{
			try
			{
				using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				var reader = new BinaryReader(stream);

				stream.Position = 0x3c;
				stream.Position = reader.ReadInt32();
				if (reader.ReadUInt32() != 0x4550) return false;
				stream.Position += 2;
				var sectionCount = reader.ReadUInt16();
				stream.Position += 12;
				var optionalHeaderSize = reader.ReadUInt16();
				stream.Position += 2;
				var optionalHeader = stream.Position;
				var dataDirectories = optionalHeader + (reader.ReadUInt16() == 0x20b ? 112 : 96);
				stream.Position = dataDirectories + 14 * 8;
				var cliHeader = reader.ReadUInt32();

				stream.Position = optionalHeader + optionalHeaderSize;
				var sections = new (uint va, uint size, uint raw)[sectionCount];
				for (var i = 0; i < sectionCount; i++)
				{
					stream.Position += 8;
					var virtualSize = reader.ReadUInt32();
					var va = reader.ReadUInt32();
					var rawSize = reader.ReadUInt32();
					var raw = reader.ReadUInt32();
					sections[i] = (va, Math.Max(virtualSize, rawSize), raw);
					stream.Position += 16;
				}
				long Offset(uint rva)
				{
					foreach (var (va, size, raw) in sections)
						if (rva >= va && rva < va + size)
							return raw + (rva - va);
					throw new BadImageFormatException();
				}

				stream.Position = Offset(cliHeader) + 8;
				var metadata = Offset(reader.ReadUInt32());
				stream.Position = metadata;
				if (reader.ReadUInt32() != 0x424A5342) return false;
				stream.Position = metadata + 12;
				var versionLength = reader.ReadInt32();
				stream.Position += versionLength + 2;
				var streamCount = reader.ReadUInt16();
				long tables = -1, strings = -1;
				var stringsSize = 0;
				for (var i = 0; i < streamCount; i++)
				{
					var offset = reader.ReadUInt32();
					var size = reader.ReadInt32();
					var nameStart = stream.Position;
					var name = new StringBuilder();
					for (int b; (b = reader.ReadByte()) != 0;)
						_ = name.Append((char)b);
					stream.Position = nameStart + ((stream.Position - nameStart + 3) & ~3);
					switch (name.ToString())
					{
						case "#~": tables = metadata + offset; break;
						case "#Strings": strings = metadata + offset; stringsSize = size; break;
						case "#-": return false;
					}
				}
				if (tables < 0 || strings < 0) return false;

				stream.Position = tables + 6;
				var heapSizes = reader.ReadByte();
				stream.Position += 1;
				var valid = reader.ReadUInt64();
				stream.Position += 8;
				var rows = new int[64];
				for (var t = 0; t < 64; t++)
					if ((valid >> t & 1) != 0)
						rows[t] = reader.ReadInt32();
				if ((heapSizes & 0x40) != 0)
					stream.Position += 4;

				var stringIndex = (heapSizes & 1) != 0 ? 4 : 2;
				var guidIndex = (heapSizes & 2) != 0 ? 4 : 2;
				int Coded(int tagBits, params int[] tableIds) => tableIds.Max(t => rows[t]) < 1 << (16 - tagBits) ? 2 : 4;
				int Simple(int tableId) => rows[tableId] < 0x10000 ? 2 : 4;
				var moduleRow = 2 + stringIndex + 3 * guidIndex;
				var typeRefRow = Coded(2, 0x00, 0x1A, 0x23, 0x01) + 2 * stringIndex;
				var typeDefRow = 4 + 2 * stringIndex + Coded(2, 0x02, 0x01, 0x1B) + Simple(0x04) + Simple(0x06);

				stream.Position += (long)rows[0x00] * moduleRow + (long)rows[0x01] * typeRefRow;
				var typeDefs = reader.ReadBytes(rows[0x02] * typeDefRow);
				stream.Position = strings;
				var heap = reader.ReadBytes(stringsSize);

				string String(int at)
				{
					var offset = stringIndex == 4 ? BitConverter.ToInt32(typeDefs, at) : BitConverter.ToUInt16(typeDefs, at);
					var end = offset;
					while (heap[end] != 0) end++;
					return Encoding.UTF8.GetString(heap, offset, end - offset);
				}

				index.byName = [];
				index.byFullName = [];
				index.nested = [];
				// Row 1 is <Module>, which GetTypes() leaves out.
				for (var row = 1; row < rows[0x02]; row++)
				{
					var at = row * typeDefRow;
					var token = 0x02000000 | (row + 1);
					var name = String(at + 4);
					Add(index.byName, name, token);
					if ((BitConverter.ToUInt32(typeDefs, at) & 7) >= 2)
						_ = index.nested.Add(token);
					else
					{
						var ns = String(at + 4 + stringIndex);
						Add(index.byFullName, ns.Length == 0 ? name : ns + "." + name, token);
					}
				}
				return true;
			}
			catch (Exception ex)
			{
				FileLog.Debug($"TypeNameIndex: cannot read {path}: {ex.Message}");
				return false;
			}
		}
	}
}
