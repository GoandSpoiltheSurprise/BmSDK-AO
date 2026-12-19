#pragma warning disable CS0169
#pragma warning disable CS0649

using BmSDK.Framework;

namespace BmSDK;

public unsafe struct FString : IDisposable
{
    private IntPtr AllocatorInstance;
    private int Num;
    private int Max;

    /// <summary>
    /// Creates a new FString from the given managed string.
    /// </summary>
    public FString(string str)
    {
        this = CreateWithEngineAllocator(str);
    }

    /// <summary>
    /// Allocates a persistent UE3 string using the game's allocator.
    /// </summary>
    public static FString CreateWithEngineAllocator(string str)
    {
        ArgumentNullException.ThrowIfNull(str);

        var characterCount = checked(str.Length + 1);
        var buffer = GameFunctions.AppRealloc(
            IntPtr.Zero,
            checked(characterCount * sizeof(char)),
            8
        );
        if (buffer == IntPtr.Zero)
        {
            throw new OutOfMemoryException("Origins could not allocate an FString buffer.");
        }

        Marshal.Copy(str.ToCharArray(), 0, buffer, str.Length);
        Marshal.WriteInt16(buffer, str.Length * sizeof(char), 0);
        return new FString
        {
            AllocatorInstance = buffer,
            Num = characterCount,
            Max = characterCount,
        };
    }

    public static implicit operator FString(string str) => new(str);

    public override readonly string? ToString()
    {
        if (AllocatorInstance == IntPtr.Zero)
        {
            return null;
        }

        return Marshal.PtrToStringUni(AllocatorInstance, Num - 1);
    }

    public void Dispose()
    {
        if (AllocatorInstance != IntPtr.Zero)
        {
            GameFunctions.AppFree(AllocatorInstance);
            AllocatorInstance = IntPtr.Zero;
        }
    }
}
