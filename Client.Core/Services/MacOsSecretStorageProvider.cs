using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Client.Core.Services;

public class MacOsSecretStorageProvider : ISecretStorageProvider
{
    private const string ServiceName = "DarkTunnel";
    private const string SecurityLibrary = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationLibrary = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(CoreFoundationLibrary)]
    private static extern void CFRelease(IntPtr cf);

    [DllImport(SecurityLibrary)]
    private static extern int SecKeychainAddGenericPassword(
        IntPtr keychain,
        uint serviceNameLength,
        string serviceName,
        uint accountNameLength,
        string accountName,
        uint passwordLength,
        byte[] passwordData,
        out IntPtr itemRef);

    [DllImport(SecurityLibrary)]
    private static extern int SecKeychainFindGenericPassword(
        IntPtr keychainOrArray,
        uint serviceNameLength,
        string serviceName,
        uint accountNameLength,
        string accountName,
        out uint passwordLength,
        out IntPtr passwordData,
        out IntPtr itemRef);

    [DllImport(SecurityLibrary)]
    private static extern int SecKeychainItemDelete(IntPtr itemRef);

    [DllImport(SecurityLibrary)]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);

    [DllImport(SecurityLibrary)]
    private static extern int SecKeychainItemModifyAttributesAndData(
        IntPtr itemRef,
        IntPtr attrList,
        uint length,
        byte[] data);

    private const int errSecSuccess = 0;
    private const int errSecItemNotFound = -25300;
    private const int errSecDuplicateItem = -25299;

    public Task SaveSecretAsync(string key, string secret)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(secret);
        var serviceNameLen = (uint)Encoding.UTF8.GetByteCount(ServiceName);
        var keyByteLen = (uint)Encoding.UTF8.GetByteCount(key);
        var itemRef = IntPtr.Zero;

        try
        {
            var status = SecKeychainAddGenericPassword(
                IntPtr.Zero,
                serviceNameLen,
                ServiceName,
                keyByteLen,
                key,
                (uint)passwordBytes.Length,
                passwordBytes,
                out itemRef);

            if (status == errSecDuplicateItem)
            {
                if (itemRef != IntPtr.Zero)
                {
                    CFRelease(itemRef);
                    itemRef = IntPtr.Zero;
                }

                status = SecKeychainFindGenericPassword(
                    IntPtr.Zero,
                    serviceNameLen,
                    ServiceName,
                    keyByteLen,
                    key,
                    out var _,
                    out var _,
                    out itemRef);

                if (status == errSecSuccess && itemRef != IntPtr.Zero)
                {
                    status = SecKeychainItemModifyAttributesAndData(itemRef, IntPtr.Zero, (uint)passwordBytes.Length, passwordBytes);
                }
            }

            if (status != errSecSuccess)
            {
                throw new Exception($"Failed to save secret to Keychain, OSStatus: {status}");
            }
        }
        finally
        {
            if (itemRef != IntPtr.Zero)
            {
                CFRelease(itemRef);
            }
        }

        return Task.CompletedTask;
    }

    public Task<string?> GetSecretAsync(string key)
    {
        var serviceNameLen = (uint)Encoding.UTF8.GetByteCount(ServiceName);
        var keyByteLen = (uint)Encoding.UTF8.GetByteCount(key);
        var dataPtr = IntPtr.Zero;
        var itemRef = IntPtr.Zero;

        try
        {
            var status = SecKeychainFindGenericPassword(
                IntPtr.Zero,
                serviceNameLen,
                ServiceName,
                keyByteLen,
                key,
                out var length,
                out dataPtr,
                out itemRef);

            if (status == errSecItemNotFound)
            {
                return Task.FromResult<string?>(null);
            }

            if (status != errSecSuccess)
            {
                throw new Exception($"Failed to get secret from Keychain, OSStatus: {status}");
            }

            var passwordBytes = new byte[length];
            Marshal.Copy(dataPtr, passwordBytes, 0, (int)length);

            var result = Encoding.UTF8.GetString(passwordBytes);
            return Task.FromResult<string?>(result);
        }
        finally
        {
            if (dataPtr != IntPtr.Zero)
            {
                SecKeychainItemFreeContent(IntPtr.Zero, dataPtr);
            }
            if (itemRef != IntPtr.Zero)
            {
                CFRelease(itemRef);
            }
        }
    }

    public Task ClearSecretAsync(string key)
    {
        var serviceNameLen = (uint)Encoding.UTF8.GetByteCount(ServiceName);
        var keyByteLen = (uint)Encoding.UTF8.GetByteCount(key);
        var dataPtr = IntPtr.Zero;
        var itemRef = IntPtr.Zero;

        try
        {
            var status = SecKeychainFindGenericPassword(
                IntPtr.Zero,
                serviceNameLen,
                ServiceName,
                keyByteLen,
                key,
                out var _,
                out dataPtr,
                out itemRef);

            if (status == errSecSuccess && itemRef != IntPtr.Zero)
            {
                SecKeychainItemDelete(itemRef);
            }
        }
        finally
        {
            if (dataPtr != IntPtr.Zero)
            {
                SecKeychainItemFreeContent(IntPtr.Zero, dataPtr);
            }
            if (itemRef != IntPtr.Zero)
            {
                CFRelease(itemRef);
            }
        }

        return Task.CompletedTask;
    }
}
