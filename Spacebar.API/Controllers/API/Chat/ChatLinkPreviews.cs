// SPDX-License-Identifier: AGPL-3.0-or-later
// Integration point: Server/Spacebar.Server/Previews/MessagePreviewService.cs owns remote fetch,
// caching and its own MESSAGE_UPDATE dispatch. Chat only enqueues a committed, permission-checked
// write; it must never fetch remote content or duplicate that worker's embed/gateway logic.
namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private sealed partial class Request
    {
        private (long Channel,long Id,long Actor)? preview;

        // EMBED_LINKS gates preview generation upstream too; check it here so a disabled channel
        // never enters the queue, even though the worker re-validates permissions before writing.
        public async Task PreparePreview(Channel ch,long message,long author,string content)
        {
            if (content.Length != 0 && Services.GetService<MessagePreviewService>() != null && await Has(ch,1UL<<14,author))
                preview = (ch.Id,message,author);
        }
        public void QueueCommittedPreview()
        {
            if (preview == null) return;
            var p = preview.Value;
            try { Services.GetService<MessagePreviewService>()?.TryQueue(p.Channel,p.Id,p.Actor); }
            catch (Exception e) { Services.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.Chat").LogError(e,"Could not enqueue preview for message {Id}",p.Id); }
        }
    }
}
