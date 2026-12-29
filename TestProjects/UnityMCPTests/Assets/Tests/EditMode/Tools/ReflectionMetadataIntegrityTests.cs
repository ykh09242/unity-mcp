using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.EditMode.Tools
{
    // Own benign CLR metadata only. No getter, method, editor, scene or asset mutation.
    // Authored/compiled in this audit; native Mono execution is not claimed.
    [Parallelizable(ParallelScope.None)]
    public class ReflectionMetadataIntegrityTests
    {
        private bool captured;
        private FieldInfo assemblyField;
        private object previousAssemblies;
        private ConcurrentDictionary<Type, string[]> extensions;
        private KeyValuePair<Type, string[]>[] previousExtensions;
        private Dictionary<string, Type> fqn,
            shortNames;
        private Dictionary<string, Type> previousFqn,
            previousShortNames;

        [SetUp]
        public void SetUp()
        {
            captured = false;
            if (EditorApplication.isCompiling)
                Assert.Ignore("Do not inspect metadata while Unity compiles.");
            assemblyField = Field(typeof(UnityReflect), "_assemblyTypeCache");
            previousAssemblies = assemblyField.GetValue(null);
            extensions = (ConcurrentDictionary<Type, string[]>)Field(typeof(UnityReflect), "ExtensionMethodCache").GetValue(null);
            previousExtensions = extensions.ToArray();
            fqn = (Dictionary<string, Type>)Field(typeof(UnityTypeResolver), "CacheByFqn").GetValue(null);
            shortNames = (Dictionary<string, Type>)Field(typeof(UnityTypeResolver), "CacheByName").GetValue(null);
            previousFqn = new Dictionary<string, Type>(fqn);
            previousShortNames = new Dictionary<string, Type>(shortNames);
            captured = true;
            var types = new[]
            {
                typeof(ReflectionMetadataFixture),
                typeof(ReflectionStaticDerived),
                typeof(IReflectionChild),
                typeof(ReflectionReferenceFixture),
                typeof(UnityEngine.MonoBehaviour),
                typeof(ReflectionMetadataIntList),
                typeof(ReflectionMetadataStringList),
                typeof(ReflectionMetadataDerived),
                typeof(ReflectionMetadataObjectComparer),
                typeof(ReflectionMetadataExtensions),
                typeof(ReflectionMetadataNestedFixture),
                typeof(ReflectionMetadataPlainMethodOwner),
                typeof(ReflectionMetadataGenericMethodOwner<int, string>),
                typeof(ReflectionMetadataOuter<int>.Plain),
                typeof(ReflectionMetadataOuter<int>.Inner<string>),
                typeof(ReflectionMetadataOuter<int>.Inner<string>.Leaf<bool>),
                typeof(ReflectionMetadataOuter<int>.Inner<string>.Flat),
                typeof(ReflectionMetadataPlainOuter.Generic<int>),
                typeof(ReflectionMetadataPlainOuter.Plain),
                typeof(List<>),
                typeof(ReflectionMetadataOuter<>),
                typeof(ReflectionMetadataOuter<>.Inner<>),
            };
            assemblyField.SetValue(
                null,
                new Dictionary<string, Type[]>
                {
                    // This controlled cache key supplies the existing Unity assembly filter.
                    // All receiver/extension/member metadata comes from actual owned CLR types.
                    ["Unity.ReflectionMetadataFixture, Version=1.0.0.0"] = types,
                }
            );
            extensions.Clear();
            fqn.Clear();
            shortNames.Clear();
            foreach (var type in types)
            {
                fqn[type.FullName] = type;
                shortNames[type.Name] = type;
            }
        }

        [TearDown]
        public void TearDown()
        {
            if (!captured)
                return;
            assemblyField.SetValue(null, previousAssemblies);
            extensions.Clear();
            foreach (var entry in previousExtensions)
                extensions[entry.Key] = entry.Value;
            fqn.Clear();
            foreach (var entry in previousFqn)
                fqn[entry.Key] = entry.Value;
            shortNames.Clear();
            foreach (var entry in previousShortNames)
                shortNames[entry.Key] = entry.Value;
        }

        [Test]
        public void InheritedObjectStaticsRemainVisibleThroughAUnitySubclass()
        {
            var destroy = Member(typeof(UnityEngine.MonoBehaviour), "Destroy");
            Assert.IsTrue((bool)destroy["data"]["found"]);
            Assert.IsTrue(destroy["data"]["overloads"].Any(m => (bool)m["is_static"] && (string)m["declaring_type"] == "Object"));
            var equals = Member(typeof(ReflectionStaticDerived), "Equals")["data"]["overloads"];
            Assert.IsTrue(equals.Any(m => (bool)m["is_static"] && m["parameters"].Count() == 2));
            Assert.IsTrue(equals.Any(m => !(bool)m["is_static"] && m["parameters"].Count() == 1));
        }

        [TestCase("Run", "method")]
        [TestCase("Value", "property")]
        [TestCase("Count", "field")]
        [TestCase("Changed", "event")]
        public void InheritedMembersRetainTheirDeclaringType(string name, string kind)
        {
            var result = Member(typeof(ReflectionStaticDerived), name)["data"];
            Assert.AreEqual(kind, (string)result["member_type"]);
            var detail = result["overloads"]?.Single() ?? result;
            Assert.AreEqual(nameof(ReflectionStaticBase), (string)detail["declaring_type"]);
            Assert.IsTrue((bool)detail["is_static"]);
            if (kind == "field")
                return;
            var inherited = Member(typeof(IReflectionChild), name)["data"];
            Assert.AreEqual(kind, (string)inherited["member_type"]);
            Assert.AreEqual(nameof(IReflectionParent), (string)(inherited["overloads"]?.Single() ?? inherited)["declaring_type"]);
        }

        [Test]
        public void HiddenStaticAppearsOnceAlongsideDifferentOverloads()
        {
            var methods = Member(typeof(ReflectionStaticDerived), "Hidden")["data"]["overloads"];
            Assert.AreEqual(2, methods.Count());
            Assert.IsNull((string)methods.Single(m => !m["parameters"].Any())["declaring_type"]);
            Assert.IsFalse((bool)Member(typeof(ReflectionStaticDerived), "Private")["data"]["found"]);
        }

        [Test]
        public void SignatureAndParametersAgreeOnNativeDirectionAndByRefModifiers()
        {
            var method = Member(typeof(ReflectionReferenceFixture), "Pass")["data"]["overloads"].Single();
            string[] expected = { "int[]", "int[]", "in int", "out int", "ref int", "ref int", "ref int", "int[]" };
            CollectionAssert.AreEqual(expected, method["parameters"].Select(p => (string)p["type"]).ToArray());
            Assert.IsTrue((bool)method["parameters"].Last()["is_params"]);
            Assert.AreEqual("void Pass(int[] a, int[] b, in int c, out int d, ref int e, ref int f, ref int g, params int[] h)", (string)method["signature"]);
            var properties = Member(typeof(ReflectionReferenceFixture), "Item")["data"]["overloads"];
            Assert.AreEqual("ref int", (string)properties.Single(p => (string)p["index_parameters"][0]["type"] == "in int")["property_type"]);
            Assert.AreEqual("ref readonly int", (string)properties.Single(p => (string)p["index_parameters"][0]["type"] == "string")["property_type"]);
        }

        [TestCase("Reference", "Value", "ref int")]
        [TestCase("ReadOnlyReference", "ReadOnlyValue", "ref readonly int")]
        public void ReturnsAndPropertiesRetainByRefModifiers(string method, string property, string expected)
        {
            var row = Member(typeof(ReflectionReferenceFixture), method)["data"]["overloads"].Single();
            Assert.AreEqual(expected, (string)row["return_type"]);
            StringAssert.StartsWith(expected + " ", (string)row["signature"]);
            Assert.AreEqual(expected, (string)Member(typeof(ReflectionReferenceFixture), property)["data"]["property_type"]);
        }

        [Test]
        public void OverloadedIndexersExposeExactIndexTypes()
        {
            var result = Member(typeof(ReflectionMetadataFixture), "Item");
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual("property", result["data"].Value<string>("member_type"));
            Assert.AreEqual(2, result["data"].Value<int>("overload_count"));
            var overloads = (JArray)result["data"]["overloads"];
            CollectionAssert.AreEquivalent(new[] { "int", "string" }, overloads.Select(p => p["index_parameters"][0].Value<string>("type")).ToArray());
            CollectionAssert.AreEquivalent(new[] { "int", "string" }, overloads.Select(p => p.Value<string>("property_type")).ToArray());
            Assert.IsTrue(overloads.All(p => p.Value<bool>("can_read") && !p.Value<bool>("can_write")));
        }

        [TestCase("Matrix", "int[,]")]
        [TestCase("Cube", "int[,,]")]
        [TestCase("Jagged", "int[][]")]
        [TestCase("Vector", "int[]")]
        public void MethodArrayReturnPreservesRank(string member, string expected)
        {
            var result = Member(typeof(ReflectionMetadataFixture), member);
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(expected, result["data"]["overloads"][0].Value<string>("return_type"));
        }

        [Test]
        public void MatrixParameterSignaturePreservesRank()
        {
            var result = Member(typeof(ReflectionMetadataFixture), "Consume");
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual("int[,,]", result["data"]["overloads"][0]["parameters"][0].Value<string>("type"));
            StringAssert.Contains("int[,,]", result["data"]["overloads"][0].Value<string>("signature"));
        }

        [Test]
        public void OrdinaryPropertyRetainsExistingFields()
        {
            var result = Member(typeof(ReflectionMetadataFixture), "Value");
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual("property", result["data"].Value<string>("member_type"));
            Assert.AreEqual("string", result["data"].Value<string>("property_type"));
            Assert.IsTrue(result["data"].Value<bool>("can_read"));
            Assert.IsTrue(result["data"].Value<bool>("can_write"));
            Assert.IsFalse(result["data"].Value<bool>("is_static"));
            Assert.IsNull(result["data"]["overloads"]);
        }

        [TestCase(typeof(ReflectionMetadataStringList), "ClosedInts", false)]
        [TestCase(typeof(ReflectionMetadataIntList), "ClosedInts", true)]
        [TestCase(typeof(ReflectionMetadataStringList), "AnyItems", true)]
        [TestCase(typeof(ReflectionMetadataDerived), "FromBase", true)]
        [TestCase(typeof(ReflectionMetadataStringList), "CovariantObjects", true)]
        [TestCase(typeof(ReflectionMetadataObjectComparer), "ContravariantStrings", true)]
        public void ExtensionLookupMatchesReceiver(Type type, string method, bool expected)
        {
            var result = Member(type, method);
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(expected, result["data"].Value<bool>("found"));
            var typeResult = Invoke("get_type", type);
            Assert.IsTrue(typeResult.Value<bool>("success"));
            Assert.AreEqual(expected, ((JArray)typeResult["data"]["extension_methods"]).Values<string>().Contains(method));
        }

        [TestCase(typeof(ReflectionMetadataOuter<int>.Plain), "ReflectionMetadataOuter<int>.Plain")]
        [TestCase(typeof(ReflectionMetadataOuter<int>.Inner<string>), "ReflectionMetadataOuter<int>.Inner<string>")]
        [TestCase(typeof(ReflectionMetadataOuter<int>.Inner<string>.Leaf<bool>), "ReflectionMetadataOuter<int>.Inner<string>.Leaf<bool>")]
        [TestCase(typeof(ReflectionMetadataOuter<int>.Inner<string>.Flat), "ReflectionMetadataOuter<int>.Inner<string>.Flat")]
        [TestCase(typeof(ReflectionMetadataPlainOuter.Generic<int>), "ReflectionMetadataPlainOuter.Generic<int>")]
        [TestCase(typeof(ReflectionMetadataPlainOuter.Plain), "ReflectionMetadataPlainOuter.Plain")]
        public void NestedTypeNamesRetainDeclaringTypesAndTheirOwnArguments(Type type, string expected)
        {
            var typeResult = Invoke("get_type", type);
            Assert.IsTrue(typeResult.Value<bool>("success"));
            Assert.AreEqual(expected, typeResult["data"].Value<string>("name"));
            var memberResult = Member(type, "Value");
            Assert.IsTrue(memberResult.Value<bool>("success"));
            Assert.AreEqual(expected, memberResult["data"].Value<string>("type_name"));
            Assert.AreEqual("int", memberResult["data"].Value<string>("property_type"));
        }

        [TestCase("Value", "property_type", "ReflectionMetadataOuter<int>.Inner<string>")]
        [TestCase("Plain", "return_type", "ReflectionMetadataOuter<int>.Plain")]
        [TestCase("Multi", "return_type", "ReflectionMetadataOuter<int>.Inner<string>.Leaf<bool>[,]")]
        [TestCase("Generic", "return_type", "Dictionary<string, ReflectionMetadataOuter<int>.Inner<string>[]>")]
        [TestCase("Field", "field_type", "ReflectionMetadataOuter<int>.Inner<string>.Flat")]
        [TestCase("Changed", "event_handler_type", "Action<ReflectionMetadataOuter<int>.Inner<string>>")]
        public void MemberTypesRetainNestedGenericIdentity(string member, string field, string expected)
        {
            var result = Member(typeof(ReflectionMetadataNestedFixture), member);
            Assert.IsTrue(result.Value<bool>("success"));
            var detail = result["data"]["overloads"]?[0] ?? result["data"];
            Assert.AreEqual(expected, detail.Value<string>(field));
        }

        [Test]
        public void NestedByRefParameterRetainsDeclaringArguments()
        {
            var result = Member(typeof(ReflectionMetadataNestedFixture), "Multi");
            Assert.IsTrue(result.Value<bool>("success"));
            var detail = result["data"]["overloads"][0];
            Assert.AreEqual("ref ReflectionMetadataOuter<int>.Inner<string>", detail["parameters"][0].Value<string>("type"));
            StringAssert.Contains("ref ReflectionMetadataOuter<int>.Inner<string> item", detail.Value<string>("signature"));
        }

        [TestCase(typeof(ReflectionMetadataPlainMethodOwner))]
        [TestCase(typeof(ReflectionMetadataGenericMethodOwner<int, string>))]
        public void GenericMethodParametersRetainTheirOwnNames(Type type)
        {
            var result = Member(type, "Echo");
            Assert.IsTrue(result.Value<bool>("success"));
            var detail = result["data"]["overloads"][0];
            Assert.AreEqual("T", detail.Value<string>("return_type"));
            Assert.AreEqual("T", detail["parameters"][0].Value<string>("type"));
            Assert.AreEqual("T Echo<T>(T value)", detail.Value<string>("signature"));
            CollectionAssert.AreEqual(new[] { "T" }, detail["generic_arguments"].Values<string>().ToArray());
        }

        [TestCase(typeof(ReflectionMetadataPlainMethodOwner))]
        [TestCase(typeof(ReflectionMetadataGenericMethodOwner<int, string>))]
        public void PartiallyOpenNestedSignaturesRetainMethodParameterNames(Type type)
        {
            var result = Member(type, "Nested");
            Assert.IsTrue(result.Value<bool>("success"));
            var detail = result["data"]["overloads"][0];
            Assert.AreEqual("ReflectionMetadataOuter<int>.Inner<T>[]", detail.Value<string>("return_type"));
            Assert.AreEqual("ref ReflectionMetadataOuter<int>.Inner<T>", detail["parameters"][0].Value<string>("type"));
            Assert.AreEqual(
                "ReflectionMetadataOuter<int>.Inner<T>[] Nested<T>(ref ReflectionMetadataOuter<int>.Inner<T> value)",
                detail.Value<string>("signature")
            );
        }

        [TestCase(typeof(List<>))]
        [TestCase(typeof(ReflectionMetadataOuter<>))]
        [TestCase(typeof(ReflectionMetadataOuter<>.Inner<>))]
        public void OpenGenericDefinitionsRetainMinimalSafeResponses(Type type)
        {
            var typeResult = Invoke("get_type", type);
            Assert.IsTrue(typeResult.Value<bool>("success"));
            Assert.IsTrue(typeResult["data"].Value<bool>("is_generic_type_definition"));
            Assert.AreEqual(type.Name, typeResult["data"].Value<string>("name"));
            Assert.IsNull(typeResult["data"]["members"]);
            var memberResult = Member(type, "Value");
            Assert.IsTrue(memberResult.Value<bool>("success"));
            Assert.IsTrue(memberResult["data"].Value<bool>("is_generic_type_definition"));
            Assert.IsFalse(memberResult["data"].Value<bool>("found"));
            Assert.AreEqual(type.FullName, memberResult["data"].Value<string>("type_name"));
        }

        [Test]
        public void WarmCacheRetainsTheSameMetadata()
        {
            var first = Invoke("get_type", typeof(ReflectionMetadataStringList));
            Assert.IsTrue(first.Value<bool>("success"));
            var names = extensions[typeof(ReflectionMetadataStringList)];
            var second = Invoke("get_type", typeof(ReflectionMetadataStringList));
            Assert.IsTrue(JToken.DeepEquals(first, second));
            Assert.AreSame(names, extensions[typeof(ReflectionMetadataStringList)]);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void SpecificTypeLookupDoesNotResolveAnAmbiguousShortName(bool constrained, bool secondCandidate)
        {
            fqn.Clear();
            shortNames.Clear();
            string shortName = nameof(ResolverCollisionA.ReflectionResolverCollision);
            Assert.IsFalse(UnityTypeResolver.TryResolve(shortName, out Type coldType, out string coldError));
            Assert.IsNull(coldType);
            StringAssert.Contains("Ambiguous", coldError);
            Type candidate = secondCandidate ? typeof(ResolverCollisionB.ReflectionResolverCollision) : typeof(ResolverCollisionA.ReflectionResolverCollision);
            Type constraint = secondCandidate ? typeof(ReflectionResolverBaseB) : typeof(ReflectionResolverBaseA);
            Assert.IsTrue(
                UnityTypeResolver.TryResolve(
                    constrained ? shortName : candidate.FullName,
                    out Type selected,
                    out string selectedError,
                    constrained ? constraint : null
                ),
                selectedError
            );
            Assert.AreSame(candidate, selected);
            Assert.IsFalse(UnityTypeResolver.TryResolve(shortName, out Type warmType, out string warmError));
            Assert.IsNull(warmType);
            StringAssert.Contains("Ambiguous", warmError);
        }

        [Test]
        public void SeparateBaseConstraintsResolveTheirOwnCandidates()
        {
            fqn.Clear();
            shortNames.Clear();
            string shortName = nameof(ResolverCollisionA.ReflectionResolverCollision);
            Assert.IsTrue(UnityTypeResolver.TryResolve(shortName, out Type first, out string firstError, typeof(ReflectionResolverBaseA)), firstError);
            Assert.AreSame(typeof(ResolverCollisionA.ReflectionResolverCollision), first);
            Assert.IsTrue(UnityTypeResolver.TryResolve(shortName, out Type second, out string secondError, typeof(ReflectionResolverBaseB)), secondError);
            Assert.AreSame(typeof(ResolverCollisionB.ReflectionResolverCollision), second);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void QualifiedCollisionsRetainTheirIdentityInEitherWarmupOrder(bool reverse)
        {
            fqn.Clear();
            shortNames.Clear();
            var types = new[] { typeof(ResolverCollisionA.ReflectionResolverCollision), typeof(ResolverCollisionB.ReflectionResolverCollision) };
            if (reverse)
                Array.Reverse(types);
            foreach (Type expected in types.Concat(types.Reverse()))
            {
                Assert.IsTrue(UnityTypeResolver.TryResolve(expected.FullName, out Type actual, out string error), error);
                Assert.AreSame(expected, actual);
                Assert.AreSame(expected, fqn[expected.FullName]);
            }
        }

        [Test]
        public void UniqueShortNameStillUsesItsCacheForRepeatedRequests()
        {
            fqn.Clear();
            shortNames.Clear();
            Type expected = typeof(ReflectionMetadataFixture);
            Assert.IsTrue(UnityTypeResolver.TryResolve(expected.Name, out Type first, out string firstError), firstError);
            Assert.AreSame(expected, first);
            Assert.AreSame(expected, shortNames[expected.Name]);
            int count = shortNames.Count;
            Assert.IsTrue(UnityTypeResolver.TryResolve(expected.Name, out Type second, out string secondError), secondError);
            Assert.AreSame(first, second);
            Assert.AreEqual(count, shortNames.Count);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GlobalTypeFullNameCacheDoesNotResolveAnAmbiguousShortName(bool globalFirst)
        {
            fqn.Clear();
            shortNames.Clear();
            string name = "ReflectionGlobalCollision" + Guid.NewGuid().ToString("N");
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.Run);
            var module = assembly.DefineDynamicModule(name);
            Type global = module.DefineType(name, TypeAttributes.Public, typeof(ReflectionResolverBaseA)).CreateType();
            Type qualified = module.DefineType("Other." + name, TypeAttributes.Public, typeof(ReflectionResolverBaseB)).CreateType();
            Assert.IsNull(Type.GetType(name, false), "Keep these types outside the resolver's calling assembly.");
            Assert.IsFalse(UnityTypeResolver.TryResolve(name, out Type cold, out string coldError));
            Assert.IsNull(cold);
            StringAssert.Contains("Ambiguous", coldError);
            var types = globalFirst ? new[] { global, qualified } : new[] { qualified, global };
            foreach (Type expected in types.Concat(types.Reverse()))
            {
                Assert.IsTrue(UnityTypeResolver.TryResolve(name, out Type actual, out string error, expected.BaseType), error);
                Assert.AreSame(expected, actual);
            }
            // Other resolutions may load metadata dependencies and invalidate the generation.
            // Establish the global FullName entry immediately before testing the warm ambiguity.
            Assert.IsTrue(UnityTypeResolver.TryResolve(name, out Type globalWarm, out string globalError, global.BaseType), globalError);
            Assert.AreSame(global, globalWarm);
            Assert.AreSame(global, fqn[name]);
            shortNames.Clear();
            Assert.IsFalse(UnityTypeResolver.TryResolve(name, out Type warm, out string warmError));
            Assert.IsNull(warm);
            StringAssert.Contains("Ambiguous", warmError);
        }

        private static JObject Member(Type type, string member) => Invoke("get_member", type, member);

        private static JObject Invoke(string action, Type type, string member = null)
        {
            // Public dispatch remains in the controlled complete-source proof. Calling
            // its editor-state preflight here could initialize unowned global services.
            var method = typeof(UnityReflect).GetMethod(action == "get_type" ? "GetTypeInfo" : "GetMemberInfo", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);
            var parameters = new ToolParams(
                new JObject
                {
                    ["action"] = action,
                    ["class_name"] = type.FullName,
                    ["member_name"] = member,
                }
            );
            return JObject.FromObject(method.Invoke(null, new object[] { parameters }));
        }

        private static FieldInfo Field(Type type, string name)
        {
            var field = type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(field, name);
            return field;
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class ReflectionStaticBase
    {
        public static int Count;
        public static int Value => 1;
        public static event Action Changed
        {
            add { }
            remove { }
        }

        public static void Run() { }

        public static void Hidden() { }

        public static void Hidden(int value) { }

        private static void Private() { }
    }

    public class ReflectionStaticDerived : ReflectionStaticBase
    {
        public static new void Hidden() { }
    }

    public interface IReflectionParent
    {
        void Run();
        int Value { get; }
        event Action Changed;
    }

    public interface IReflectionChild : IReflectionParent { }

    public class ReflectionReferenceFixture
    {
        private int value;
        public ref int Value => ref value;
        public ref readonly int ReadOnlyValue => ref value;
        public ref int this[in int key] => ref value;
        public ref readonly int this[string key] => ref value;

        public ref int Reference() => ref value;

        public ref readonly int ReadOnlyReference() => ref value;

        public void Pass([Out] int[] a, [In, Out] int[] b, in int c, out int d, ref int e, [In] ref int f, [In, Out] ref int g, params int[] h) => d = 0;
    }

    public class ReflectionMetadataFixture
    {
        public int this[int index] => throw new InvalidOperationException("Metadata only; do not invoke.");
        public string this[string key] => throw new InvalidOperationException("Metadata only; do not invoke.");
        public string Value { get; set; }

        public int[,] Matrix() => throw new InvalidOperationException("Metadata only; do not invoke.");

        public int[,,] Cube() => throw new InvalidOperationException("Metadata only; do not invoke.");

        public int[][] Jagged() => throw new InvalidOperationException("Metadata only; do not invoke.");

        public int[] Vector() => throw new InvalidOperationException("Metadata only; do not invoke.");

        public void Consume(int[,,] cube) => throw new InvalidOperationException("Metadata only; do not invoke.");
    }

    public class ReflectionMetadataOuter<T>
    {
        public class Plain
        {
            public int Value => throw new InvalidOperationException("Metadata only; do not invoke.");
        }

        public class Inner<U>
        {
            public int Value => throw new InvalidOperationException("Metadata only; do not invoke.");

            public class Leaf<V>
            {
                public int Value => throw new InvalidOperationException("Metadata only; do not invoke.");
            }

            public class Flat
            {
                public int Value => throw new InvalidOperationException("Metadata only; do not invoke.");
            }
        }
    }

    public class ReflectionMetadataPlainOuter
    {
        public class Generic<T>
        {
            public int Value => throw new InvalidOperationException("Metadata only; do not invoke.");
        }

        public class Plain
        {
            public int Value => throw new InvalidOperationException("Metadata only; do not invoke.");
        }
    }

    public class ReflectionMetadataNestedFixture
    {
        public ReflectionMetadataOuter<int>.Inner<string> Value => throw new InvalidOperationException("Metadata only; do not invoke.");
        public ReflectionMetadataOuter<int>.Inner<string>.Flat Field;
        public event Action<ReflectionMetadataOuter<int>.Inner<string>> Changed
        {
            add { }
            remove { }
        }

        public ReflectionMetadataOuter<int>.Plain Plain() => throw new InvalidOperationException("Metadata only; do not invoke.");

        public ReflectionMetadataOuter<int>.Inner<string>.Leaf<bool>[,] Multi(ref ReflectionMetadataOuter<int>.Inner<string> item) =>
            throw new InvalidOperationException("Metadata only; do not invoke.");

        public Dictionary<string, ReflectionMetadataOuter<int>.Inner<string>[]> Generic() =>
            throw new InvalidOperationException("Metadata only; do not invoke.");
    }

    public class ReflectionMetadataPlainMethodOwner
    {
        public T Echo<T>(T value) => throw new InvalidOperationException("Metadata only; do not invoke.");

        public ReflectionMetadataOuter<int>.Inner<T>[] Nested<T>(ref ReflectionMetadataOuter<int>.Inner<T> value) =>
            throw new InvalidOperationException("Metadata only; do not invoke.");
    }

    public class ReflectionMetadataGenericMethodOwner<A, B>
    {
        public T Echo<T>(T value) => throw new InvalidOperationException("Metadata only; do not invoke.");

        public ReflectionMetadataOuter<int>.Inner<T>[] Nested<T>(ref ReflectionMetadataOuter<int>.Inner<T> value) =>
            throw new InvalidOperationException("Metadata only; do not invoke.");
    }

    public class ReflectionMetadataBase<T> { }

    public class ReflectionResolverBaseA { }

    public class ReflectionResolverBaseB { }

    public class ReflectionMetadataDerived : ReflectionMetadataBase<int> { }

    public class ReflectionMetadataIntList : List<int> { }

    public class ReflectionMetadataStringList : List<string> { }

    public class ReflectionMetadataObjectComparer : IComparer<object>
    {
        public int Compare(object x, object y) => throw new InvalidOperationException("Metadata only; do not invoke.");
    }

    public static class ReflectionMetadataExtensions
    {
        public static int ClosedInts(this ICollection<int> value) => 0;

        public static int AnyItems<T>(this ICollection<T> value) => 0;

        public static int FromBase<T>(this ReflectionMetadataBase<T> value) => 0;

        public static int CovariantObjects(this IEnumerable<object> value) => 0;

        public static int ContravariantStrings(this IComparer<string> value) => 0;
    }
}

namespace MCPForUnityTests.EditMode.Tools.ResolverCollisionA
{
    public class ReflectionResolverCollision : MCPForUnityTests.EditMode.Tools.ReflectionResolverBaseA { }
}

namespace MCPForUnityTests.EditMode.Tools.ResolverCollisionB
{
    public class ReflectionResolverCollision : MCPForUnityTests.EditMode.Tools.ReflectionResolverBaseB { }
}
