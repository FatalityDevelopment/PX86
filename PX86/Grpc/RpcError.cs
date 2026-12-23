namespace PX86.Grpc;

internal sealed class RpcError(int status, string message) : Exception(message)
{
    public int Status => status;
    public static RpcError Invalid(string message = "Invalid protobuf request") => new(3, message);
    public static RpcError Unsupported() => new(12, "Operation not implemented for this target");
    public static RpcError Unavailable(string message = "No game running") => new(9, message);
    public static RpcError BufferSize() => new(8, "Message does not fit in a .NET buffer");
}
