using QuimeraReader.Application.Common;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Application.Interfaces;
using QuimeraReader.Application.Books.DTOs;

namespace QuimeraReader.Application.Books.Queries.GetCategories;

public class GetCategoriesQueryHandler : IRequestHandler<GetCategoriesQuery, List<CategoryDto>>
{
    private readonly IAppDbContext _dbContext;

    public GetCategoriesQueryHandler(IAppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<List<CategoryDto>> Handle(GetCategoriesQuery request, CancellationToken cancellationToken)
    {
        var raw = await _dbContext.Categories
            .Select(c => new {
                c.Id,
                c.Name,
                c.IsUserGenerated,
                BookCount = c.Books.Count,
                SampleBookId = c.Books.Where(b => b.Book.CoverImagePath != null && b.Book.CoverImagePath != "")
                                      .Select(b => (int?)b.BookId)
                                      .FirstOrDefault()
            })
            .OrderBy(c => c.Name)
            .ToListAsync(cancellationToken);

        var versions = await CoverUrls.VersionsAsync(_dbContext.Books, raw.Select(c => c.SampleBookId), cancellationToken);
        return raw.Select(c => new CategoryDto {
            Id = c.Id,
            Name = c.Name,
            IsUserGenerated = c.IsUserGenerated,
            BookCount = c.BookCount,
            SampleCoverUrl = CoverUrls.Sample(c.SampleBookId, versions)
        }).ToList();
    }
}
