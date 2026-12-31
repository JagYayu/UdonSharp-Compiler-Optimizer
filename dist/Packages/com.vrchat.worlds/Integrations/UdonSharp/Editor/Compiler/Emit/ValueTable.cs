
using System;
using System.Collections.Generic;
using UdonSharp.Compiler.Assembly;
using UdonSharp.Compiler.Symbols;
using UnityEngine;

namespace UdonSharp.Compiler.Emit
{
    /// <summary>
    /// Represents a value that needs to be stored on the heap for a constant, user field/local variable, or internally generated value for expression results
    /// </summary>
    internal class ValueTable
    {
        public AssemblyModule Module { get; }
        public ValueTable ParentTable { get; }

        private ValueTable _lazyGlobalTable;
        public ValueTable GlobalTable
        {
            get
            {
                if (_lazyGlobalTable != null)
                    return _lazyGlobalTable;
                
                ValueTable currentTable = this;
                while (currentTable.ParentTable != null)
                    currentTable = currentTable.ParentTable;

                _lazyGlobalTable = currentTable;
                _lazyGlobalTable.LazyInitTable();

                return _lazyGlobalTable;
            }
        }

        public bool IsRoot => ParentTable == null;

        private List<ValueTable> _childTables;
        private List<Value> _values;
        private Dictionary<string, int> _uniqueIDTracker;
        private Dictionary<Symbol, Value> _userValues;

        private HashSet<string> _nameCollisionCheckSet;

        // U#_OPT: only trackers opened since the previous flush can need a copy.
        private List<Value> _pendingCows;

        // U#_OPT: memoized constant lookup instead of a linear scan over every global value
        private Dictionary<ConstantLookupKey, Value> _constantValueCache;

        private struct ConstantLookupKey : IEquatable<ConstantLookupKey>
        {
            private readonly TypeSymbol _type;
            private readonly object _value;
            private readonly bool _isNull;

            public ConstantLookupKey(TypeSymbol type, object value)
            {
                _type = type;
                _value = value;
                _isNull = value == null;
            }

            public bool Equals(ConstantLookupKey other)
            {
                if (!ReferenceEquals(_type, other._type) || _isNull != other._isNull)
                    return false;

                return _isNull || _value.Equals(other._value);
            }

            public override bool Equals(object obj)
            {
                return obj is ConstantLookupKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                int hash = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_type);
                return _isNull ? hash : (hash * 397) ^ _value.GetHashCode();
            }
        }

        public List<Value> Values => _values ?? new List<Value>();

        public ValueTable(AssemblyModule module, ValueTable parent)
        {
            Module = module;
            ParentTable = parent;
            _nameCollisionCheckSet = new HashSet<string>(); // U#_OPT: chain lookup in NamesContain instead of copying the parent set
        }

        private bool _initialized;
        private void LazyInitTable()
        {
            if (!_initialized)
            {
                _childTables = new List<ValueTable>();
                _values = new List<Value>();

                _uniqueIDTracker = new Dictionary<string, int>(); // U#_OPT: chain lookup in TryGetCounter instead of copying the parent dictionary

                _userValues = new Dictionary<Symbol, Value>();

                _initialized = true;
            }
        }

        public void AddChildTable(ValueTable child)
        {
            LazyInitTable();
            _childTables.Add(child);
        }

        public Value CreateInternalValue(TypeSymbol type, string debugName = null)
        {
            return CreateValueInternal(type, null, Value.ValueFlags.Internal, debugName);
        }

        public Value GetConstantValue(TypeSymbol type, object value, string debugName = null)
        {
            Dictionary<ConstantLookupKey, Value> cache = GlobalTable._constantValueCache; // U#_OPT
            if (cache == null)
            {
                cache = new Dictionary<ConstantLookupKey, Value>();
                GlobalTable._constantValueCache = cache;
            }

            ConstantLookupKey key = new ConstantLookupKey(type, value);
            Value foundValue;

            if (cache.TryGetValue(key, out foundValue))
                return foundValue;

            // Primitive and string constants are immutable and inserted through this
            // dictionary. Keep the SDK equality scan for null (also UdonThis) and
            // objects whose equality and hash implementations may disagree.
            if (!(value is string || value is int || value is bool || value is uint ||
                  value is long || value is ulong || value is char || value is byte ||
                  value is sbyte || value is short || value is ushort || value is float ||
                  value is double || value is decimal))
            {
                foreach (Value globalValue in GlobalTable._values)
                {
                    if (globalValue.IsConstant && ReferenceEquals(globalValue.UserType, type) &&
                        Equals(globalValue.DefaultValue, value))
                    {
                        cache[key] = globalValue;
                        return globalValue;
                    }
                }
            }

            Value constVal = GlobalTable.CreateValueInternal(type, null, Value.ValueFlags.Constant, debugName);

            constVal.DefaultValue = value;
            cache[key] = constVal; // U#_OPT

            return constVal;
        }

        public Value CreateGlobalInternalValue(TypeSymbol type, string debugName = null)
        {
            return GlobalTable.CreateValueInternal(type, null, Value.ValueFlags.InternalGlobal, debugName);
        }

        public Value GetUdonThisValue(TypeSymbol type)
        {
            foreach (Value globalValue in GlobalTable._values)
            {
                if ((globalValue.Flags & Value.ValueFlags.UdonThis) != 0 &&
                    globalValue.UdonType == type)
                {
                    return globalValue;
                }
            }

            return GlobalTable.CreateValueInternal(type, null, 
                Value.ValueFlags.UdonThis | Value.ValueFlags.Constant, "this");
        }

        public Value GetUserValue(Symbol userSymbol)
        {
            Value userValue = FindUserValue(userSymbol);

            if (userValue != null)
                return userValue;

            switch (userSymbol)
            {
                case LocalSymbol localSymbol:
                    userValue = CreateValueInternal(localSymbol.Type, userSymbol, Value.ValueFlags.Local, userSymbol.Name);
                    break;
                case FieldSymbol fieldSymbol:
                    userValue = GlobalTable.CreateValueInternal(fieldSymbol.Type, userSymbol, Value.ValueFlags.Field, userSymbol.Name);
                    GlobalTable._userValues.Add(userSymbol, userValue);
                    
                    userValue.SetAssociatedSymbol(userSymbol);
                    break;
                default:
                    throw new InvalidOperationException("Was unable to create user value");
            }

            LazyInitTable();
            if (!_userValues.ContainsKey(userSymbol)) // Already added above
                _userValues.Add(userSymbol, userValue);
            
            return userValue;
        }

        private Value FindUserValue(Symbol userSymbol)
        {
            Value userValue = null;
            if (_initialized && _userValues.TryGetValue(userSymbol, out userValue))
                return userValue;

            if (ParentTable != null)
                userValue = ParentTable.FindUserValue(userSymbol);

            if (userValue == null)
                return null;
            
            LazyInitTable();
            _userValues.Add(userSymbol, userValue);

            return userValue;
        }

        public Value CreateParameterValue(string parameterID, TypeSymbol type)
        {
            return GlobalTable.CreateValueInternal(type, null, Value.ValueFlags.Parameter, parameterID);
        }

        public Value CreateReflectionValue(string parameterID, TypeSymbol type, object value)
        {
            Value newValue = GlobalTable.CreateValueInternal(type, null, Value.ValueFlags.Reflection, parameterID);
            newValue.DefaultValue = value;

            return newValue;
        }

        // U#_OPT: walk the parent chain instead of copying the whole name set into every child table
        private bool NamesContain(string name)
        {
            for (ValueTable table = this; table != null; table = table.ParentTable)
            {
                if (table._nameCollisionCheckSet != null && table._nameCollisionCheckSet.Contains(name))
                    return true;
            }

            return false;
        }

        // U#_OPT: walk the parent chain instead of copying the whole counter dictionary into every child table
        private bool TryGetCounter(string name, out int counter)
        {
            for (ValueTable table = this; table != null; table = table.ParentTable)
            {
                if (table._uniqueIDTracker != null && table._uniqueIDTracker.TryGetValue(name, out counter))
                    return true;
            }

            counter = 0;
            return false;
        }

        private string GetUniqueValueName(TypeSymbol type, Value.ValueFlags flags, string symbolName)
        {
            string uniqueName;

            symbolName = UdonSharpUtils.UnmanglePropertyFieldName(symbolName);

            if ((flags & Value.ValueFlags.Field) != 0 || 
                (flags & Value.ValueFlags.Parameter) != 0 ||
                (flags & Value.ValueFlags.Reflection) != 0)
            {
                uniqueName = symbolName;
            }
            else
            {
                string namePrefix = "";

                switch (flags)
                {
                    case Value.ValueFlags.Constant:
                        namePrefix = "const_";
                        break;
                    case Value.ValueFlags.Internal:
                        namePrefix = "intnl_";
                        break;
                    case Value.ValueFlags.Local:
                        namePrefix = "lcl_";
                        break;
                    case Value.ValueFlags.Parameter:
                        namePrefix = "param_";
                        break;
                    case Value.ValueFlags.PropertyBackingField:
                        namePrefix = "prop_";
                        break;
                    case Value.ValueFlags.UdonThis:
                        namePrefix = "this_";
                        break;
                    case Value.ValueFlags.InternalGlobal:
                        namePrefix = "gintnl_";
                        break;
                }
                
                string valueName = $"__{namePrefix}{(symbolName != null ? $"{symbolName}_" : "")}{type.UdonType.ExternSignature}";

                if (!TryGetCounter(valueName, out int counter)) // U#_OPT
                {
                    _uniqueIDTracker.Add(valueName, 0);
                }

                uniqueName = $"{valueName}_{counter}";

                _uniqueIDTracker[valueName] = counter + 1;
            }

            if (NamesContain(uniqueName)) // U#_OPT
                throw new InvalidOperationException($"Cannot allocate a symbol with the same name twice: {uniqueName}");

            _nameCollisionCheckSet.Add(uniqueName);

            return uniqueName;
        }

        private Value CreateValueInternal(TypeSymbol type, Symbol associatedSymbol, Value.ValueFlags flags, string name = null)
        {
            LazyInitTable();

            if ((flags & Value.ValueFlags.Local) != 0 && IsRoot)
                throw new InvalidOperationException("Local values cannot be created in the root table.");
            
            Value newVal = new Value(this, GetUniqueValueName(type, flags, name), type, flags);
            
            newVal.TableIndex = _values.Count;
            _values.Add(newVal);
            return newVal;
        }

        // Collect in original depth-first allocation order. Nested lists and sets
        // per lexical scope needlessly rehashed the same symbols at every level.
        public List<Value> GetAllUniqueChildValues()
        {
            var found = new List<Value>();
            CollectValues(found, new HashSet<string>(StringComparer.Ordinal));
            return found;
        }

        private void CollectValues(List<Value> found, HashSet<string> names)
        {
            if (!_initialized)
                return;
            foreach (var value in _values)
                if (names.Add(value.UniqueID))
                    found.Add(value);
            foreach (var child in _childTables)
                child.CollectValues(found, names);
        }

        private List<ValueTable> GetAllChildValueTables()
        {
            List<ValueTable> currentChildren = new List<ValueTable>();

            if (_initialized)
            {
                currentChildren.Add(this);

                foreach (ValueTable childTable in _childTables)
                    currentChildren.AddRange(childTable.GetAllChildValueTables());
            }

            return currentChildren;
        }
        
        public void FlattenTableCountersToGlobal()
        {
            Dictionary<string, int> namedSymbolMaxCount = new Dictionary<string, int>();

            foreach (ValueTable childTable in GetAllChildValueTables())
            {
                foreach (var childSymbolCounter in childTable._uniqueIDTracker)
                {
                    if (namedSymbolMaxCount.ContainsKey(childSymbolCounter.Key))
                        namedSymbolMaxCount[childSymbolCounter.Key] = Mathf.Max(namedSymbolMaxCount[childSymbolCounter.Key], childSymbolCounter.Value);
                    else
                        namedSymbolMaxCount.Add(childSymbolCounter.Key, childSymbolCounter.Value);
                }
            }

            foreach (var childSymbolNameCount in namedSymbolMaxCount)
            {
                if (GlobalTable._uniqueIDTracker.ContainsKey(childSymbolNameCount.Key))
                    GlobalTable._uniqueIDTracker[childSymbolNameCount.Key] = Mathf.Max(GlobalTable._uniqueIDTracker[childSymbolNameCount.Key], childSymbolNameCount.Value);
                else
                    GlobalTable._uniqueIDTracker.Add(childSymbolNameCount.Key, childSymbolNameCount.Value);
            }
        }

        internal void TrackCow(Value value)
        {
            if (value.PendingDirty || value.IsConstant || value.IsLocal || value.IsInternal)
                return;

            value.PendingDirty = true;
            (_pendingCows ??= new List<Value>()).Add(value);
        }

        public void DirtyAllValues()
        {
            for (var table = this; table != null; table = table.ParentTable)
            {
                var pending = table._pendingCows;
                if (pending == null || pending.Count == 0)
                    continue;
                // Registration order is expression order. Copies and their temporary
                // names must still be allocated in the SDK's original table order.
                if (pending.Count > 1)
                    pending.Sort((x, y) => x.TableIndex.CompareTo(y.TableIndex));
                foreach (var value in pending)
                {
                    value.PendingDirty = false;
                    value.MarkDirty();
                }
                pending.Clear();
            }
        }
    }
}
