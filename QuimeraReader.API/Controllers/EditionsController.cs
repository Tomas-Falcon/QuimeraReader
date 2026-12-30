using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.API.Security;
using QuimeraReader.Infrastructure;

namespace QuimeraReader.API.Controllers;

/// <summary>Ediciones de una misma obra (otra traducción, otra editorial): libros independientes que se enlazan a mano.</summary>
[ApiController]
[Route("api/books/{bookId:int}/editions")]
public class EditionsController : ControllerBase
{
    private readonly AppDbContext _dbContext;

    public EditionsController(AppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    /// <summary>Las otras ediciones de este libro.</summary>
    [Authorize(Policy = Policies.Reader)]
    [HttpGet]
    public async Task<IActionResult> Get(int bookId)
    {
        var group = await _dbContext.Books.AsNoTracking().Where(b => b.Id == bookId).Select(b => b.EditionGroup).FirstOrDefaultAsync();
        if (group == null) return Ok(Array.Empty<object>());
        return Ok(await SeriesController.ProjectBooks(
            _dbContext.Books.AsNoTracking().Where(b => b.EditionGroup == group && b.Id != bookId), User.GetUserId()).ToListAsync());
    }

    /// <summary>Enlaza dos libros; si alguno ya tenía ediciones, los dos grupos pasan a ser uno.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("{otherId:int}")]
    public async Task<IActionResult> Link(int bookId, int otherId)
    {
        if (bookId == otherId) return BadRequest("Un libro no es otra edición de sí mismo.");
        var pair = await _dbContext.Books.Where(b => b.Id == bookId || b.Id == otherId).ToListAsync();
        if (pair.Count != 2) return NotFound();

        var groups = pair.Select(b => b.EditionGroup).OfType<string>().Distinct().ToList();
        var group = groups.FirstOrDefault() ?? Guid.NewGuid().ToString("N");
        foreach (var book in await _dbContext.Books.Where(b => b.EditionGroup != null && groups.Contains(b.EditionGroup)).ToListAsync())
            book.EditionGroup = group;
        foreach (var book in pair) book.EditionGroup = group;
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    /// <summary>Saca un libro de su grupo de ediciones.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpDelete]
    public async Task<IActionResult> Unlink(int bookId)
    {
        var book = await _dbContext.Books.FindAsync(bookId);
        if (book == null) return NotFound();
        book.EditionGroup = null;
        await _dbContext.SaveChangesAsync();
        return Ok();
    }
}
