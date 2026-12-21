using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Migrated from the former ProductMutationLeaseSelfTest (Wave 4): the
/// SID-scoped, ACL-protected product-mutation lease must be user-scoped,
/// exclusive within a namespace yet reusable across owners and users, and fail
/// closed on every construction/access failure.
/// </summary>
[Collection("ValidationStorageGlobal")]
public class ProductMutationLeaseTests
{
    private const string UserSidA = "S-1-5-21-111111111-222222222-333333333-1001";
    private const string UserSidB = "S-1-5-21-111111111-222222222-333333333-1002";

    [Fact]
    public void TryBuildUserScopedName_IsStablePerUserAndDistinctAcrossUsers()
    {
        Assert.True(ProductMutationLease.TryBuildUserScopedName(UserSidA, out string first));
        Assert.True(ProductMutationLease.TryBuildUserScopedName(UserSidA, out string second));
        Assert.Equal(first, second);

        Assert.True(ProductMutationLease.TryBuildUserScopedName(UserSidB, out string other));
        Assert.NotEqual(first, other);
    }

    [Theory]
    [InlineData("S-1-5-21-evil\\Global\\TabDock")]
    [InlineData("not-a-sid")]
    [InlineData("S-1-5-21-\u001B")]
    public void TryBuildUserScopedName_UnsafeIdentityTextIsRejected(string sidText)
    {
        Assert.False(ProductMutationLease.TryBuildUserScopedName(sidText, out _));
    }

    [Fact]
    public void TryBuildMutexSecurity_GrantsOnlyCurrentUserRequiredRights()
    {
        var userSid = new SecurityIdentifier(UserSidA);
        var foreignSid = new SecurityIdentifier(UserSidB);

        Assert.True(ProductMutationLease.TryBuildMutexSecurity(userSid, out MutexSecurity? security));
        Assert.NotNull(security);

        Assert.Equal(userSid, security!.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);

        int allowRuleCount = 0;
        foreach (MutexAccessRule rule in security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            targetType: typeof(SecurityIdentifier)))
        {
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.False(rule.IsInherited);
            Assert.Equal(userSid, rule.IdentityReference);
            Assert.Equal(ProductMutationLease.RequiredMutexRights, rule.MutexRights);
            allowRuleCount++;
        }

        bool foreignNotGranted = !security.GetAccessRules(
                includeExplicit: true,
                includeInherited: true,
                targetType: typeof(SecurityIdentifier))
            .Cast<MutexAccessRule>()
            .Any(rule => rule.IdentityReference is SecurityIdentifier ruleSid
                && ruleSid.Equals(foreignSid)
                && rule.AccessControlType == AccessControlType.Allow);
        Assert.Equal(1, allowRuleCount);
        Assert.True(foreignNotGranted);
    }

    [Fact]
    public void Lease_IsExclusiveThenReusableAndRecoversAbandonedOwnership()
    {
        string name = ProductMutationLease.NamePrefix + "lease-test-" + Guid.NewGuid().ToString("N");
        Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? first, name));
        using (first)
        {
            bool secondAcquired = false;
            Thread secondThread = new(() =>
            {
                if (ProductMutationLease.TryAcquire(out ProductMutationLease? second, name))
                {
                    secondAcquired = true;
                    second?.Dispose();
                }
            });
            secondThread.Start();
            secondThread.Join();
            Assert.False(secondAcquired, "a second same-user owner must not acquire the held lease");
        }

        Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? afterRelease, name));
        afterRelease!.Dispose();

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? currentUserSid = identity.User;
        Assert.NotNull(currentUserSid);
        Assert.True(ProductMutationLease.TryBuildMutexSecurity(currentUserSid!, out MutexSecurity? ownerSecurity));
        Assert.NotNull(ownerSecurity);

        using var ownerReady = new ManualResetEventSlim(false);
        using var ownerMayExit = new ManualResetEventSlim(false);
        Mutex? abandonedMutex = null;
        try
        {
            Thread abandonedOwner = new(() =>
            {
                abandonedMutex = MutexAcl.Create(
                    initiallyOwned: false,
                    name,
                    out _,
                    ownerSecurity!);
                abandonedMutex.WaitOne();
                ownerReady.Set();
                // Deliberately do not release or dispose: Windows abandons the
                // mutex when this owner thread exits, and the next waiter must
                // recover ownership through AbandonedMutexException.
                ownerMayExit.Wait();
            });
            abandonedOwner.Start();
            Assert.True(ownerReady.Wait(TimeSpan.FromSeconds(2)), "abandoned-owner setup timed out");
            ownerMayExit.Set();
            abandonedOwner.Join();

            // Keep abandonedMutex rooted until after TryAcquire succeeds so GC
            // finalization cannot close the handle and destroy the kernel mutex
            // before AbandonedMutexException is exercised.
            Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? recovered, name));
            GC.KeepAlive(abandonedMutex);
            recovered!.Dispose();
        }
        finally
        {
            abandonedMutex?.Dispose();
        }
    }

    [Fact]
    public void Lease_AccessDeniedAndConstructionFailures_FailClosed()
    {
        string deniedName = @"Global\TabDock-lease-denied-test-" + Guid.NewGuid().ToString("N");
        MutexSecurity deniedSecurity = new();
        deniedSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using (Mutex deniedMutex = MutexAcl.Create(
                   initiallyOwned: false,
                   deniedName,
                   out _,
                   deniedSecurity))
        {
            Assert.True(ProductMutationLease.TryAcquire(out _, deniedName) == false,
                "an access-denied pre-existing object must not be acquired or weakened");
        }

        var userSid = new SecurityIdentifier(UserSidA);

        // Synthetic ACL-construction failure must fail closed without creating.
        var factoryFailurePlatform = new CountingPlatform();
        Assert.False(ProductMutationLease.TryAcquire(
            out ProductMutationLease? constructionLease,
            @"Local\TabDock-lease-construction-failure-test-" + Guid.NewGuid().ToString("N"),
            factoryFailurePlatform,
            () => userSid,
            _ => throw new InvalidOperationException("synthetic ACL construction failure")));
        constructionLease?.Dispose();
        Assert.False(factoryFailurePlatform.CreateCalled);

        // Unprovable current-user identity must fail closed without opening.
        var identityFailurePlatform = new CountingPlatform();
        Assert.False(ProductMutationLease.TryAcquire(
            out ProductMutationLease? identityLease,
            @"Local\TabDock-lease-identity-failure-test-" + Guid.NewGuid().ToString("N"),
            identityFailurePlatform,
            () => null,
            null));
        identityLease?.Dispose();
        Assert.False(identityFailurePlatform.OpenCalled);

        // A pre-existing object with unexpected security is closed, never used.
        Mutex leakedHandle = new(initiallyOwned: false);
        var handleFailurePlatform = new CountingPlatform
        {
            OpenResult = true,
            HandleToReturn = leakedHandle,
            SecurityMatches = false,
        };
        Assert.False(ProductMutationLease.TryAcquire(
            out ProductMutationLease? handleLease,
            @"Local\TabDock-lease-handle-failure-test-" + Guid.NewGuid().ToString("N"),
            handleFailurePlatform,
            () => userSid,
            _ => ProductMutationLease.TryBuildMutexSecurity(userSid, out MutexSecurity? security)
                ? security
                : null));
        Assert.Null(handleLease);
        Assert.True(leakedHandle.SafeWaitHandle.IsClosed);
    }

    [Fact]
    public void DiagnosticCommands_DoNotRequireTheMutationLease()
    {
        using var fixture = new TempValidationRootsFixture();
        ProductStorage valRoot = fixture.CreateValidationStorage("diag-root", "diag-run");

        using var holderReady = new ManualResetEventSlim(false);
        using var releaseHolder = new ManualResetEventSlim(false);
        bool holderAcquired = false;
        Thread holder = new(() =>
        {
            using (ProductStorage.OverrideForTests(valRoot))
            {
                if (ProductMutationLease.TryAcquire(out ProductMutationLease? heldLease))
                {
                    using (heldLease)
                    {
                        holderAcquired = true;
                        holderReady.Set();
                        releaseHolder.Wait(TimeSpan.FromSeconds(30));
                        return;
                    }
                }
            }
            holderReady.Set();
        });
        holder.Start();
        try
        {
            Assert.True(holderReady.Wait(TimeSpan.FromSeconds(5)), "lease holder setup timed out");
            Assert.True(holderAcquired, "holder thread must acquire the default storage-scoped mutation lease");

            using (ProductStorage.OverrideForTests(valRoot))
            {
                Assert.False(
                    ProductMutationLease.TryAcquire(out ProductMutationLease? contender),
                    "test thread must not acquire the held default storage-scoped mutation lease");
                contender?.Dispose();

                Assert.Equal(0, DiagnosticCommandLine.Run(new DiagnosticCommandRequest
                {
                    Kind = DiagnosticCommandKind.Version,
                }));
                Assert.Equal(0, DiagnosticCommandLine.Run(new DiagnosticCommandRequest
                {
                    Kind = DiagnosticCommandKind.Doctor,
                }));
                Assert.Equal(0, DiagnosticCommandLine.Run(new DiagnosticCommandRequest
                {
                    Kind = DiagnosticCommandKind.PendingRecovery,
                }));
            }
        }
        finally
        {
            releaseHolder.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void DifferentUserScopedLeases_CanCoexist()
    {
        Assert.True(ProductMutationLease.TryBuildUserScopedName(UserSidA, out string nameA));
        Assert.True(ProductMutationLease.TryBuildUserScopedName(UserSidB, out string nameB));

        Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? leaseA, nameA));
        using (leaseA)
        {
            Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? leaseB, nameB));
            leaseB!.Dispose();
        }
    }

    [Fact]
    public void TryBuildStorageScopedName_OrdinaryProductionKeepsExactSidMutexName()
    {
        using var fixture = new TempValidationRootsFixture();
        ProductStorage production = fixture.CreateProductionStorage();

        Assert.False(production.IsValidationRoot);
        Assert.True(ProductMutationLease.TryBuildStorageScopedName(UserSidA, production, out string scopedName));
        Assert.Equal(ProductMutationLease.NamePrefix + UserSidA, scopedName);

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        string currentSid = identity.User!.Value;
        using (ProductStorage.OverrideForTests(production))
        {
            Assert.True(ProductMutationLease.TryGetCurrentUserName(out string currentName));
            Assert.Equal(ProductMutationLease.NamePrefix + currentSid, currentName);

            var capturing = new CountingPlatform();
            Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? lease, platform: capturing));
            using (lease)
            {
                Assert.Equal(ProductMutationLease.NamePrefix + currentSid, capturing.LastName);
            }
        }
    }

    [Fact]
    public void TryBuildStorageScopedName_ValidationRootUsesDeterministicShortSha256Suffix()
    {
        using var fixture = new TempValidationRootsFixture();
        ProductStorage valA = fixture.CreateValidationStorage("root-a", "run-a");
        ProductStorage valB = fixture.CreateValidationStorage("root-b", "run-b");

        Assert.True(ProductMutationLease.TryBuildStorageScopedName(UserSidA, valA, out string nameA));
        Assert.True(ProductMutationLease.TryBuildStorageScopedName(UserSidA, valB, out string nameB));

        string expectedCanonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(valA.EffectiveDirectory))
            .ToLowerInvariant();
        string expectedHash16 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expectedCanonical)), 0, 8)
            .ToLowerInvariant();
        string expectedNameA = ProductMutationLease.NamePrefix + UserSidA + ProductMutationLease.ValidationScopeSuffix + expectedHash16;

        Assert.Equal(expectedNameA, nameA);
        Assert.NotEqual(nameA, nameB);
        Assert.NotEqual(ProductMutationLease.NamePrefix + UserSidA, nameA);

        // Case and trailing separator differences canonicalize to the same mutex name.
        Assert.True(ProductMutationLease.TryBuildValidationScopedName(
            UserSidA,
            valA.EffectiveDirectory.ToUpperInvariant() + Path.DirectorySeparatorChar,
            out string altSpellingNameA));
        Assert.Equal(nameA, altSpellingNameA);
    }

    [Fact]
    public void TryBuildStorageScopedName_NullStorageFailsClosed()
    {
        Assert.False(ProductMutationLease.TryBuildStorageScopedName(UserSidA, storage: null, out string scopedName));
        Assert.Equal(string.Empty, scopedName);
    }

    [Fact]
    public void TryBuildValidationScopedName_EquivalentPathSpellingsResolveToSameMutexName()
    {
        using var fixture = new TempValidationRootsFixture();
        // Use a long folder name (>8 chars with spaces) so NTFS volumes with 8.3
        // generation enabled expose a distinct short-name alias.
        ProductStorage valLong = fixture.CreateValidationStorage("validation root with long name", "run-alias");
        string canonicalPath = valLong.EffectiveDirectory;

        Assert.True(ProductMutationLease.TryBuildValidationScopedName(UserSidA, canonicalPath, out string baseline));

        // Case, trailing separator, forward-slash, and '.'/'..' segment aliases.
        string upperWithTrailingSlash = canonicalPath.ToUpperInvariant() + Path.DirectorySeparatorChar;
        string withDotSegments = Path.Combine(canonicalPath, ".", "sub", "..") + Path.AltDirectorySeparatorChar;
        string withForwardSlashes = canonicalPath.Replace('\\', '/');

        Assert.True(ProductMutationLease.TryBuildValidationScopedName(UserSidA, upperWithTrailingSlash, out string upperName));
        Assert.True(ProductMutationLease.TryBuildValidationScopedName(UserSidA, withDotSegments, out string dotName));
        Assert.True(ProductMutationLease.TryBuildValidationScopedName(UserSidA, withForwardSlashes, out string slashName));
        Assert.Equal(baseline, upperName);
        Assert.Equal(baseline, dotName);
        Assert.Equal(baseline, slashName);

        // Extended/device namespaces and relative paths fail closed.
        Assert.False(ProductMutationLease.TryBuildValidationScopedName(UserSidA, @"\\?\" + canonicalPath, out _));
        Assert.False(ProductMutationLease.TryBuildValidationScopedName(UserSidA, Path.Combine("relative", "validation-root"), out _));

        // Non-existent child paths under an existing ancestor normalize consistently
        // (and match 8.3 short-path ancestors when the volume generates short names).
        string missingLeaf = Path.Combine(canonicalPath, "future-child", "nested");
        string missingLeafAlt = Path.Combine(canonicalPath.ToUpperInvariant(), "future-child", ".", "nested") + Path.DirectorySeparatorChar;
        Assert.True(ProductMutationLease.TryBuildValidationScopedName(UserSidA, missingLeaf, out string missingBaseline));
        Assert.True(ProductMutationLease.TryBuildValidationScopedName(UserSidA, missingLeafAlt, out string missingAltName));
        Assert.Equal(missingBaseline, missingAltName);

        string? shortPath = GetShortPathOrNull(canonicalPath);
        if (shortPath != null)
        {
            Assert.True(ProductMutationLease.TryBuildValidationScopedName(UserSidA, shortPath, out string shortName));
            Assert.Equal(baseline, shortName);

            string shortMissingLeaf = Path.Combine(shortPath, "future-child", "nested");
            Assert.True(ProductMutationLease.TryBuildValidationScopedName(UserSidA, shortMissingLeaf, out string shortMissingName));
            Assert.Equal(missingBaseline, shortMissingName);
        }
    }

    private static string? GetShortPathOrNull(string path)
    {
        var buffer = new StringBuilder(1024);
        uint length = NativeMethods.GetShortPathName(path, buffer, (uint)buffer.Capacity);
        if (length == 0 || length >= buffer.Capacity)
            return null;
        string shortPath = buffer.ToString();
        return string.Equals(shortPath, path, StringComparison.OrdinalIgnoreCase)
            ? null
            : shortPath;
    }

    [Fact]
    public void TryAcquire_RefusedStorage_FailsClosedWithoutTouchingMutex()
    {
        using var fixture = new TempValidationRootsFixture();
        ProductStorage refused = fixture.CreateRefusedStorage();
        Assert.False(refused.IsUsable);

        Assert.False(ProductMutationLease.TryBuildStorageScopedName(UserSidA, refused, out _));

        using (ProductStorage.OverrideForTests(refused))
        {
            var platform = new CountingPlatform();
            Assert.False(ProductMutationLease.TryAcquire(out ProductMutationLease? lease, platform: platform));
            Assert.Null(lease);
            Assert.False(platform.OpenCalled);
            Assert.False(platform.CreateCalled);
        }
    }

    [Fact]
    public void ValidationRoots_CanAcquireSimultaneouslyWithEachOtherAndProduction()
    {
        using var fixture = new TempValidationRootsFixture();
        ProductStorage production = fixture.CreateProductionStorage();
        ProductStorage valA = fixture.CreateValidationStorage("root-a", "run-a");
        ProductStorage valB = fixture.CreateValidationStorage("root-b", "run-b");

        // Distinct mutex names across production + two validation roots can all be held simultaneously.
        Assert.True(ProductMutationLease.TryBuildStorageScopedName(UserSidA, production, out string prodName));
        Assert.True(ProductMutationLease.TryBuildStorageScopedName(UserSidA, valA, out string valNameA));
        Assert.True(ProductMutationLease.TryBuildStorageScopedName(UserSidA, valB, out string valNameB));
        Assert.NotEqual(prodName, valNameA);
        Assert.NotEqual(prodName, valNameB);
        Assert.NotEqual(valNameA, valNameB);

        Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? prodLease, prodName));
        using (prodLease)
        {
            Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? valLeaseA, valNameA));
            using (valLeaseA)
            {
                Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? valLeaseB, valNameB));
                valLeaseB!.Dispose();
            }
        }

        // Default storage-driven TryAcquire (name: null) isolates two A02 validation roots from each other.
        using (ProductStorage.OverrideForTests(valA))
        {
            Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? leaseA));
            using (leaseA)
            {
                bool acquiredB = false;
                Thread otherRootThread = new(() =>
                {
                    using (ProductStorage.OverrideForTests(valB))
                    {
                        if (ProductMutationLease.TryAcquire(out ProductMutationLease? leaseB))
                        {
                            acquiredB = true;
                            leaseB?.Dispose();
                        }
                    }
                });
                otherRootThread.Start();
                otherRootThread.Join();
                Assert.True(acquiredB, "a distinct A02 validation root must acquire its own isolated lease concurrently");
            }
        }
    }

    [Fact]
    public void SameValidationRoot_MutuallyExcludesConcurrentAcquisitions()
    {
        using var fixture = new TempValidationRootsFixture();
        ProductStorage valA = fixture.CreateValidationStorage("root-shared", "run-shared");

        using (ProductStorage.OverrideForTests(valA))
        {
            Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? first));
            using (first)
            {
                bool secondAcquired = false;
                Thread contender = new(() =>
                {
                    using (ProductStorage.OverrideForTests(valA))
                    {
                        if (ProductMutationLease.TryAcquire(out ProductMutationLease? second))
                        {
                            secondAcquired = true;
                            second?.Dispose();
                        }
                    }
                });
                contender.Start();
                contender.Join();
                Assert.False(secondAcquired, "two owners targeting the same A02 validation root must mutually exclude each other");
            }

            // Once released, the same validation root lease can be re-acquired.
            Assert.True(ProductMutationLease.TryAcquire(out ProductMutationLease? reacquired));
            reacquired!.Dispose();
        }
    }

    private sealed class TempValidationRootsFixture : IDisposable
    {
        private readonly string _baseDir;
        private readonly string _productionDir;
        private readonly string _candidatePath;

        public TempValidationRootsFixture()
        {
            _baseDir = Path.Combine(Path.GetTempPath(), "TabDock-LeaseTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_baseDir);
            _productionDir = Path.Combine(_baseDir, "production-profile");
            Directory.CreateDirectory(_productionDir);
            _candidatePath = Path.Combine(_baseDir, "TabDock.exe");
            File.WriteAllText(_candidatePath, string.Empty);
        }

        public ProductStorage CreateProductionStorage()
            => ProductStorage.Resolve(null, null, _candidatePath, _productionDir);

        public ProductStorage CreateValidationStorage(string folderName, string runId)
        {
            string root = Path.Combine(_baseDir, folderName);
            Directory.CreateDirectory(root);
            ProductStorage.WriteRunMarker(root, runId, _candidatePath);
            ProductStorage resolved = ProductStorage.Resolve(root, runId, _candidatePath, _productionDir);
            Assert.True(resolved.IsUsable, $"Expected usable validation root, got refusal: {resolved.RefusalReason}");
            Assert.True(resolved.IsValidationRoot);
            return resolved;
        }

        public ProductStorage CreateRefusedStorage()
        {
            string root = Path.Combine(_baseDir, "refused-root");
            Directory.CreateDirectory(root);
            return ProductStorage.Resolve(root, null, _candidatePath, _productionDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_baseDir))
                    Directory.Delete(_baseDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private sealed class CountingPlatform : ProductMutationLease.IProductMutationLeasePlatform
    {
        public bool OpenCalled { get; private set; }
        public bool CreateCalled { get; private set; }
        public string? LastName { get; private set; }
        public bool OpenResult { get; init; }
        public Mutex? HandleToReturn { get; init; }
        public bool SecurityMatches { get; init; } = true;

        public bool TryOpenExisting(string name, MutexRights rights, out Mutex? mutex)
        {
            OpenCalled = true;
            LastName = name;
            mutex = HandleToReturn;
            return OpenResult;
        }

        public Mutex Create(
            bool initiallyOwned,
            string name,
            out bool createdNew,
            MutexSecurity security)
        {
            CreateCalled = true;
            LastName = name;
            createdNew = true;
            return HandleToReturn ?? new Mutex(initiallyOwned: false);
        }

        public bool HasExpectedSecurity(Mutex mutex, SecurityIdentifier currentUserSid)
            => SecurityMatches;
    }
}
