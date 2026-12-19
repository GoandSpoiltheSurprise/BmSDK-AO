using BmSDK.Framework;

namespace BmSDK;

public struct FName
{
    public static readonly FName None = new(0);

    public int Index;
    public int Number;

    /// <summary>
    /// Creates a new FName with the given index.
    /// </summary>
    public FName(int index)
    {
        Index = index;
        Number = 0;
    }

    /// <summary>
    /// Creates a new FName for the given string, reusing existing names where possible.
    /// </summary>
    public unsafe FName(string? name)
    {
        if (name is null)
        {
            Index = None.Index;
            Number = None.Number;
            return;
        }

        // Get TCHAR* from string
        fixed (char* namePtr = name)
        fixed (FName* thisPtr = &this)
        {
            // Call native func
            GameFunctions.NameInit((IntPtr)thisPtr, (IntPtr)namePtr, 0, 1, 0);
        }
    }

    public static implicit operator FName(string? str) => new(str);

    public static implicit operator string(FName name) => name.ToString();

    public override unsafe string ToString()
    {
        var GNames = (FNameEntry***)MemUtil.GetPointer<byte>(GameInfo.GlobalOffsets.GNames);
        var GNamesData = *GNames;
        var entry = GNamesData[Index];
        var namePtr = (IntPtr)((byte*)entry + sizeof(FNameEntry));

        // Origins uses a 32-bit FNameEntry flags field, so text begins at
        // +0x0c.  The low bit of the entry index selects UTF-16 versus ANSI.
        var str = (entry->Index & 1) != 0
            ? Marshal.PtrToStringUni(namePtr)
            : Marshal.PtrToStringAnsi(namePtr);

        str = Guard.NotNull(str);
        return Number == 0 ? str : $"{str}_{Number - 1}";

    }

#pragma warning disable CS0649
    private unsafe struct FNameEntry
    {
        public uint Flags;
        public int Index;
        public FNameEntry* HashNext;
    }
#pragma warning restore CS0649
}
