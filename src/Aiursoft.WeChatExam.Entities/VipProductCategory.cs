using System.ComponentModel.DataAnnotations.Schema;

namespace Aiursoft.WeChatExam.Entities;

/// <summary>
/// Join entity linking a bundle VIP product to a covered total category (course).
/// </summary>
public class VipProductCategory
{
    public Guid VipProductId { get; set; }

    [ForeignKey(nameof(VipProductId))]
    public VipProduct? VipProduct { get; set; }

    public Guid TotalCategoryId { get; set; }

    [ForeignKey(nameof(TotalCategoryId))]
    public TotalCategory? TotalCategory { get; set; }
}
