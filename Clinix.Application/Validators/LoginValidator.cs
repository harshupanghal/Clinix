using Clinix.Application.Common;
using Clinix.Application.Dtos;
using FluentValidation;

namespace Clinix.Application.Validators;
public class LoginModelValidator : AbstractValidator<LoginModel>
    {
    public LoginModelValidator()
        {
        RuleFor(x => x.Phone)
            .NotEmpty().WithMessage("Phone is required.")
            .Must(phone => PhoneNumbers.IsValid(PhoneNumbers.Normalize(phone)))
            .WithMessage("Enter a valid phone number.");

        RuleFor(x => x.Password)
            .NotEmpty().WithMessage("Password is required.");
        }
    }
