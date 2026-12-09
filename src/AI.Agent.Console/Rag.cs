using OpenAI;
using OpenAI.Embeddings;
using System;
using System.ClientModel;
using System.Collections.Generic;
using System.Net;
using System.Numerics.Tensors;
using System.Text;
using System.Text.Json.Nodes;

namespace AI.Agent.ConsoleApp
{
    public class Rag
    {
        private readonly EmbeddingClient EmbeddingsClient;
        public Rag(string apiKey)
        {
            this.EmbeddingsClient = new EmbeddingClient("text-embedding-3-small", 
                new ApiKeyCredential(apiKey));
        }
        public async Task<float[]> GetEmbeddings(string input)
        {
            var response = await EmbeddingsClient.GenerateEmbeddingAsync(input);
            return response.Value.ToFloats().ToArray();
        }
        public List<string> FixedLengthChunking(string text, int chunkSize = 500, int overlap = 50)
        {
            if(chunkSize < 0 || !(0<= overlap && overlap < chunkSize))
            {
                throw new Exception("Require chunkSize > 0 and 0 <= overlap < chunkSize");
            }
            List<string> chunks = new List<string>();
            int start = 0;
            while(start  < text.Length)
            {
                int end = start + chunkSize;
                var temp = start + chunkSize <= text.Length ? text.Substring(start, chunkSize) : text.Substring(start);
                start = end < text.Length ? end - overlap : end;
                if (temp.Trim().Length > 0)
                    chunks.Add(temp);
            }
            return chunks;
        }
        public async Task<List<JsonObject>> VectorSearch(string query, List<string> chunks, int topk = 3)
        {
            var chunksEmbeddings = new List<float[]>();
            foreach (var item in chunks)
            {
                var em = await GetEmbeddings(item);
                chunksEmbeddings.Add(em);
            }
            var queryEmb = await GetEmbeddings(query);
            var sims = new List<float>();
            var list = new List<JsonObject>();
            int i = 0;
            foreach (var chunkEmb in chunksEmbeddings)
            {
                
                float similarity = TensorPrimitives.CosineSimilarity(queryEmb, chunkEmb);
                list.Add(new JsonObject { ["similarity"] = similarity, ["ind"] = i, ["chunk"] = chunks[i] });
                i++;
            }
            var res = list.OrderByDescending(a => (float)a["similarity"]).Take(topk);
            return res.ToList();
        }

    }
}
