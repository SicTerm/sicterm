using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>
/// Codex on Windows runs its commands as accounts of its own, in the group CodexSandboxUsers. They read the default folder of worktrees since Codex opened
/// %LOCALAPPDATA% to them, but not every folder a user may choose: one made right in the user's profile is closed to them. A worktree there is opened to
/// that group for reading, and nothing else is: the folder chosen, and whatever else is in it, keeps the access it has.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class CodexSandboxReads
{
    private const string Group = "CodexSandboxUsers";

    /// <summary>The group's SID; null where Codex has made none on this PC.</summary>
    public static string? Account()
    {
        try { return new NTAccount(Environment.MachineName, Group).Translate(typeof(SecurityIdentifier)).Value; }
        // No such group, or Windows could not say.
        catch (SystemException) { return null; }
    }

    /// <summary>
    /// Lets <paramref name="account"/> read a worktree SicTerm has just made, unless it can already. The folder is held from before it is looked at until its rules are
    /// set, and they are set on what is held: another that came to its path meanwhile is not opened to anyone.
    /// </summary>
    /// <param name="isIt">Whether the folder at the path is that very worktree, asked while it is held. Where it is not, nothing is changed.</param>
    /// <returns>Whether it is that worktree, and the account can read it now.</returns>
    public static bool Allow(string worktreePath, string account, Func<bool> isIt)
    {
        try
        {
            using var held = FolderIdentity.HoldForAccess(worktreePath);
            if (held is null || !isIt()) return false;
            // A drive that keeps no rules is open to everyone, and none can be set there.
            if (!FolderIdentity.KeepsAccessRules(held)) return true;
            var access = new HeldRules(held);
            if (Reads(access, account)) return true;
            access.Add(new FileSystemAccessRule(new SecurityIdentifier(account), FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            access.SetOn(held);
            return Reads(new HeldRules(held), account);
        }
        catch (SystemException) { return false; }
    }

    /// <summary>The access rules of a folder that is open, read from it and set on it with no path. .NET's own class for a folder's (<see cref="DirectorySecurity"/>) goes by one.</summary>
    private sealed class HeldRules(SafeHandle folder) : NativeObjectSecurity(isContainer: true, ResourceType.FileObject, folder, AccessControlSections.Access)
    {
        public void Add(FileSystemAccessRule rule) => AddAccessRule(rule);
        public void SetOn(SafeHandle folder) => Persist(folder, AccessControlSections.Access);

        public override Type AccessRightType => typeof(FileSystemRights);
        public override Type AccessRuleType => typeof(FileSystemAccessRule);
        public override Type AuditRuleType => typeof(FileSystemAuditRule);
        public override AccessRule AccessRuleFactory(IdentityReference identity, int rights, bool isInherited, InheritanceFlags inheritance, PropagationFlags propagation, AccessControlType type) =>
            new DirectorySecurity().AccessRuleFactory(identity, rights, isInherited, inheritance, propagation, type);
        public override AuditRule AuditRuleFactory(IdentityReference identity, int rights, bool isInherited, InheritanceFlags inheritance, PropagationFlags propagation, AuditFlags flags) =>
            new DirectorySecurity().AuditRuleFactory(identity, rights, isInherited, inheritance, propagation, flags);
    }

    /// <summary>Whether a folder's rules let the account read it and all that is made in it: by itself, or as one of the users of this PC.</summary>
    internal static bool Reads(CommonObjectSecurity access, string account)
    {
        string[] names = [account, Sid(WellKnownSidType.WorldSid), Sid(WellKnownSidType.AuthenticatedUserSid), Sid(WellKnownSidType.BuiltinUsersSid)];
        var (here, below) = (false, false);
        foreach (FileSystemAccessRule rule in access.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (!names.Contains(rule.IdentityReference.Value)) continue;
            if (rule.AccessControlType == AccessControlType.Deny)
            {
                // Windows goes by the first rule that fits, and one of the folder's own comes before an inherited one.
                if (!DeniesReading((int)rule.FileSystemRights) || rule.IsInherited && here && below) continue;
                return false;
            }
            if (!CanRead((int)rule.FileSystemRights)) continue;
            here |= !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly);
            below |= rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) && !rule.PropagationFlags.HasFlag(PropagationFlags.NoPropagateInherit);
        }
        return here && below;

        static string Sid(WellKnownSidType known) => new SecurityIdentifier(known, null).Value;
    }

    /// <summary>Whether rights are those to read and run, by their own names or by the generic ones a rule for what is made later may have.</summary>
    private static bool CanRead(int rights)
    {
        const int read = (int)FileSystemRights.ReadAndExecute;
        return (rights & read) == read || (rights & GenericAll) != 0 || (rights & GenericRead) != 0 && (rights & GenericExecute) != 0;
    }

    /// <summary>Whether rights that are denied have any of those in them. Reading the rules themselves, which nearly every set of rights has, is none of them.</summary>
    private static bool DeniesReading(int rights) => (rights & ((int)(FileSystemRights.ReadAndExecute & ~FileSystemRights.ReadPermissions) | GenericAll | GenericRead | GenericExecute)) != 0;

    private const int GenericAll = 0x10000000, GenericExecute = 0x20000000, GenericRead = unchecked((int)0x80000000);
}
