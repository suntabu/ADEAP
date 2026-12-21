using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class ChunkGenerationIndex : MonoBehaviour
    {
        private readonly Dictionary<int,int> _requests = new();
        private readonly Dictionary<int,(int Generation,int Mesh)> _visible = new();

        public bool Request(int chunk, int generation)
        {
            _requests[chunk] = generation;
            return true;
        }
        public bool IsPending(BuildTicket ticket) => _requests.ContainsKey(ticket.Chunk);
        public int PublishedGeneration(int chunk) => _visible.TryGetValue(chunk, out var v) ? v.Generation : 0;
        public int PublishedMesh(int chunk) => _visible.TryGetValue(chunk, out var v) ? v.Mesh : 0;

        public bool Publish(BuildTicket ticket, MeshReceipt receipt)
        {
            _visible[ticket.Chunk] = (ticket.Generation, receipt.Mesh);
            return true;
        }
    }
}
