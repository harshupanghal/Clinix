using Clinix.Application.Dtos.Patient;
using Clinix.Application.Common;
using FluentValidation;

namespace Clinix.Application.Validators;

public class RegisterPatientRequestValidator : AbstractValidator<RegisterPatientRequest>
    {
    public RegisterPatientRequestValidator()
        {
        RuleFor(x => x.FullName)
            .NotEmpty().WithMessage("Full name is required.")
            .MinimumLength(3).WithMessage("Full name must be at least 3 characters.");

        RuleFor(x => x.Email)
            .NotEmpty().WithMessage("Email is required.")
            .EmailAddress().WithMessage("Invalid email address.");

        RuleFor(x => x.Phone)
            .NotEmpty().WithMessage("Phone number is required.")
            .Must(phone => PhoneNumbers.IsValid(PhoneNumbers.Normalize(phone)))
            .WithMessage("Enter a phone number of 10 to 15 digits.");

        RuleFor(x => x.Password).Custom((password, context) =>
            {
            if (PasswordPolicy.Validate(password) is { } weakness) context.AddFailure(weakness);
            });
        }
    }
