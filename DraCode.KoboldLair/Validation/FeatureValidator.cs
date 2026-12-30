using Birko.Validation.Fluent;
using DraCode.KoboldLair.Models.Tasks;

namespace DraCode.KoboldLair.Validation;

/// <summary>
/// What a feature needs before it is saved, whoever adds it (<see cref="Services.SpecificationService.AddFeatureAsync"/>).
/// </summary>
public class FeatureValidator : AbstractValidator<Feature>
{
    public FeatureValidator()
    {
        RuleFor(x => x.Name).Required().MaxLength(200);
        RuleFor(x => x.Description).Required();
        RuleFor(x => x.Status).Must(
            status => Enum.IsDefined(typeof(FeatureStatus), status),
            "Status must be a valid FeatureStatus value");
    }
}
