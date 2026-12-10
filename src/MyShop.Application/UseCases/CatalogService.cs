using MyShop.Application.Ports.In;
using MyShop.Application.Ports.Out;
using Microsoft.Extensions.Logging;
using MyShop.Domain.Common;

namespace MyShop.Application.UseCases;

public sealed class CatalogService(IItemRepository items, ILogger<CatalogService> logger) : ICatalogService
{
    public async Task<IReadOnlyList<ItemDto>> ListAvailableAsync(CancellationToken ct = default) =>
        [.. (await items.ListAsync(publishedOnly: true, ct)).Select(ItemDto.From)];

    /// <remarks>Each successful view is logged (and so shipped to the Merkle log): it is the anonymous page used to
    /// put a known number of log entries through the pipeline in the load tests.</remarks>
    public async Task<Result<ItemDto>> GetAsync(Guid id, CancellationToken ct = default)
    {
        Result<ItemDto> result = await items.FindAsync(id, ct)
            .Bind(i => i.EnsureSellable())
            .Map(ItemDto.From);
        return result.Match(
            item => { logger.ItemViewed(item.Id, item.Name); return result; },
            _ => result);
    }
}
