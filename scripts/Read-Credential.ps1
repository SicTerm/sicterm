[CmdletBinding()]
param(
    # The credential's name in Credential Manager: its "Internet or network address".
    [Parameter(Mandatory)] [string]$Name,
    # What its user name and its password hold, for the message that says how to make it.
    [Parameter(Mandatory)] [string]$UserNameHolds,
    [Parameter(Mandatory)] [string]$PasswordHolds
)
<#
Outputs a generic credential of this Windows account from Credential Manager as a PSCredential, so a publishing script reads its
key when it runs, and no other program inherits it from the environment. The secret is copied straight into a SecureString: printed
by mistake, the credential shows none of it, and no message here holds the user name or the secret. A credential that is missing,
or lacks its user name or password, throws with its name and how to make it.
#>
$ErrorActionPreference = 'Stop'
if (-not ('SicTermScripts.CredentialReader' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Security;

namespace SicTermScripts
{
    public static class CredentialReader
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            public uint Flags, Type;
            public IntPtr TargetName, Comment;
            public long LastWritten;
            public uint BlobSize;
            public IntPtr Blob;
            public uint Persist, AttributeCount;
            public IntPtr Attributes, TargetAlias, UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern void CredFree(IntPtr credential);

        // Windows' error code, 0 when the credential was read, -1 when its secret is no UTF-16. The type is generic (1); the secret is UTF-16, as Windows saves it.
        public static int Read(string target, out string userName, out SecureString secret)
        {
            userName = null;
            secret = new SecureString();
            IntPtr found;
            if (!CredReadW(target, 1, 0, out found)) return Marshal.GetLastWin32Error();
            try
            {
                var credential = (Credential)Marshal.PtrToStructure(found, typeof(Credential));
                if (credential.BlobSize % 2 != 0) return -1;
                userName = Marshal.PtrToStringUni(credential.UserName);
                for (int at = 0; at + 1 < credential.BlobSize; at += 2) secret.AppendChar((char)Marshal.ReadInt16(credential.Blob, at));
                secret.MakeReadOnly();
                return 0;
            }
            finally { CredFree(found); }
        }
    }
}
'@
}

$userName = $null
$secret = $null
$code = [SicTermScripts.CredentialReader]::Read($Name, [ref]$userName, [ref]$secret)
$problem = if ($code -eq 1168) { 'is not in Windows Credential Manager' }
    elseif ($code -eq -1) { 'holds a password that is not UTF-16 text' }
    elseif ($code -ne 0) { throw "The credential $Name could not be read from Windows Credential Manager (Windows error $code)." }
    elseif ([string]::IsNullOrWhiteSpace($userName)) { 'has no user name in Windows Credential Manager' }
    elseif ($secret.Length -eq 0) { 'has no password in Windows Credential Manager' }
if ($problem) {
    throw "The credential $Name $problem. To make it: Credential Manager > Windows Credentials > Add a generic credential, with Internet or network address: $Name; User name: $UserNameHolds; Password: $PasswordHolds."
}
[pscredential]::new($userName, $secret)
