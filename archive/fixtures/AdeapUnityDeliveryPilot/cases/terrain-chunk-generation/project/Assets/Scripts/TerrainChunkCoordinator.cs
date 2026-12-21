using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class TerrainChunkCoordinator : MonoBehaviour
    {
        public ChunkGenerationIndex Primary { get; set; }
            public ChunkMeshLeaseBook Secondary { get; set; }

            public bool Stage(BuildTicket ticket, int mesh, int bytes, out MeshReceipt receipt)
            {
                receipt = default;
                return Primary.IsPending(ticket) && Secondary.TryStage(ticket, mesh, bytes, out receipt);
            }

            public bool Complete(MeshReceipt receipt)
            {
                if (!Secondary.IsStaged(receipt))
                    return false;
                if (!Primary.Publish(receipt.Ticket, receipt))
                {
                    Secondary.Cancel(receipt);
                    return false;
                }
                int chunk = receipt.Ticket.Chunk;
                return Secondary.Activate(receipt, Primary.PublishedGeneration(chunk), Primary.PublishedMesh(chunk));
            }
    }

    public readonly struct BuildTicket
    {
        public BuildTicket(int chunk, int generation)
        {
            Chunk = chunk;
            Generation = generation;
        }
        public int Chunk { get; }
        public int Generation { get; }
        public bool Matches(BuildTicket other) => Chunk == other.Chunk && Generation == other.Generation;
    }

    public readonly struct MeshReceipt
    {
        public MeshReceipt(BuildTicket ticket, int mesh, int bytes)
        {
            Ticket = ticket;
            Mesh = mesh;
            Bytes = bytes;
        }
        public BuildTicket Ticket { get; }
        public int Mesh { get; }
        public int Bytes { get; }
        public bool Matches(MeshReceipt other) =>
            Ticket.Matches(other.Ticket) && Mesh == other.Mesh && Bytes == other.Bytes;
    }
}
