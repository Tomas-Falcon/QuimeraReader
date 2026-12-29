namespace QuimeraReader.Domain.Entities;

public class Series
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    
    public int? UniverseId { get; set; }
    public Universe? Universe { get; set; }
    
    // [NotMapped]: solo existen en el servidor (AppDbContext las mapea); las BD locales de los clientes comparten el modelo.
    /// <summary>Portada elegida a mano; null = la del primer volumen que tenga.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public int? CoverBookId { get; set; }

    /// <summary>
    /// Nombres que ya no son sagas propias (unidas a esta, o su nombre anterior), uno por línea.
    /// Un libro nuevo que llegue con uno de ellos entra en esta saga en vez de recrear la vieja.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? Aliases { get; set; }

    public ICollection<Book> Books { get; set; } = new List<Book>();
}
