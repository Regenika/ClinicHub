using ClinicHub.Core.Entities;

namespace ClinicHub.Api.Modules.Integrations.Cards;

// Таблица карточек (ADR-0016): Excel-файл, который собирается на компьютере клиники из фотографий бумажных карт.
// Сервер читает из него только то, что нужно рассылке: кто пациент, можно ли ему слать рекламу и какие услуги он делал.
// Медицинские сведения (аллергии, жалобы, рекомендации врачей) из файла не читаются и в базу не попадают.

/// <summary>Категория услуг пациента по таблице карточек («лазерная эпиляция», «пилинг»…) — для отбора в рассылку.</summary>
public class PatientCategory
{
    public int Id { get; set; }

    public int PatientId { get; set; }
    public Patient? Patient { get; set; }

    public string Category { get; set; } = "";
}
