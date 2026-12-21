using System.ComponentModel.DataAnnotations.Schema;

namespace Aiursoft.WeChatExam.Entities;

/// <summary>
/// Join entity linking a bundle VIP product to a covered institution (real exams).
/// </summary>
public class VipProductInstitution
{
    public Guid VipProductId { get; set; }

    [ForeignKey(nameof(VipProductId))]
    public VipProduct? VipProduct { get; set; }

    public Guid InstitutionId { get; set; }

    [ForeignKey(nameof(InstitutionId))]
    public Institution? Institution { get; set; }
}
