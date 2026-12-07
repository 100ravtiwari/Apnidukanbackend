using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Dukan.API.Data;
using Dukan.API.DTOs.Auth;
using Dukan.API.DTOs.Common;
using Dukan.API.Models;

namespace Dukan.API.Services;

public class AuthService : IAuthService
{
    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly ISmsService _smsService;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Otp, DateTime ExpiresAt)> _mobileOtpCache = new();

    public AuthService(AppDbContext context, IConfiguration config, ISmsService smsService)
    {
        _context = context;
        _config = config;
        _smsService = smsService;
    }

    public async Task<ApiResponse<AuthResponseDto>> RegisterAsync(RegisterDto dto)
    {
        var existingUser = await _context.Users
            .AnyAsync(u => u.Email.ToLower() == dto.Email.Trim().ToLower());

        if (existingUser)
        {
            return ApiResponse<AuthResponseDto>.Fail("A user with this email address already exists.");
        }

        var allowedRoles = new[] { "Customer", "DeliveryBoy", "OrderManager" };
        var role = !string.IsNullOrWhiteSpace(dto.Role) && allowedRoles.Contains(dto.Role.Trim(), StringComparer.OrdinalIgnoreCase)
            ? allowedRoles.First(r => r.Equals(dto.Role.Trim(), StringComparison.OrdinalIgnoreCase))
            : "Customer";

        var user = new User
        {
            Name = dto.Name.Trim(),
            Email = dto.Email.Trim().ToLower(),
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password),
            Phone = dto.Phone?.Trim(),
            Address = dto.Address?.Trim(),
            City = dto.City?.Trim(),
            Pincode = dto.Pincode?.Trim(),
            Role = role,
            CreatedAt = DateTime.UtcNow
        };

        _context.Users.Add(user);
        await _context.SaveChangesAsync();

        var (token, expiresAt) = GenerateJwtToken(user);

        var response = new AuthResponseDto
        {
            Token = token,
            ExpiresAt = expiresAt,
            User = MapToUserDto(user)
        };

        return ApiResponse<AuthResponseDto>.Ok(response, "Registration successful!");
    }

    public async Task<ApiResponse<UserDto>> RegisterDeliveryPartnerAsync(RegisterDeliveryPartnerDto dto)
    {
        var rawDigits = new string(dto.Phone.Where(char.IsDigit).ToArray());
        if (rawDigits.Length < 10)
        {
            return ApiResponse<UserDto>.Fail("Please enter a valid 10-digit mobile number.");
        }
        var phone10 = rawDigits[^10..];

        // 1. Verify Mobile OTP (against memory cache & dbo.UserLoginOtps)
        var (otpValid, otpError) = await VerifyAndConsumeMobileOtpAsync(phone10, dto.Otp.Trim());
        if (!otpValid)
        {
            return ApiResponse<UserDto>.Fail(otpError ?? "Invalid or expired OTP.");
        }

        // 2. Validate Driving License
        var dlClean = dto.DrivingLicense.Trim().ToUpper();
        if (string.IsNullOrWhiteSpace(dlClean) || dlClean.Length < 5)
        {
            return ApiResponse<UserDto>.Fail("Please enter a valid Driving License number (e.g. UK03 2024 0012345).");
        }

        var dlExists = await _context.Users.AnyAsync(u => u.DrivingLicense != null && u.DrivingLicense.ToUpper() == dlClean);
        if (dlExists)
        {
            return ApiResponse<UserDto>.Fail("A delivery partner with this Driving License is already registered.");
        }

        // 3. Check Phone / Email Duplication
        var users = await _context.Users.ToListAsync();
        var phoneExists = users.Any(u => !string.IsNullOrEmpty(u.Phone) && new string(u.Phone.Where(char.IsDigit).ToArray()).EndsWith(phone10));
        if (phoneExists)
        {
            return ApiResponse<UserDto>.Fail("An account with this mobile number already exists. Please login or contact admin.");
        }

        var emailClean = !string.IsNullOrWhiteSpace(dto.Email)
            ? dto.Email.Trim().ToLower()
            : $"rider_{phone10}@dukan.local";

        if (users.Any(u => u.Email.Equals(emailClean, StringComparison.OrdinalIgnoreCase)))
        {
            return ApiResponse<UserDto>.Fail("An account with this email address already exists.");
        }

        // 4. Create Delivery Partner with ApprovalStatus = "Pending"
        var user = new User
        {
            Name = dto.Name.Trim(),
            Email = emailClean,
            Phone = $"+91 {phone10}",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password),
            Role = "DeliveryBoy",
            DrivingLicense = dlClean,
            DrivingLicenseUrl = dto.DrivingLicenseUrl?.Trim(),
            AadharCardNumber = dto.AadharCardNumber?.Trim(),
            AadharCardUrl = dto.AadharCardUrl?.Trim(),
            VehicleType = string.IsNullOrWhiteSpace(dto.VehicleType) ? "Motorcycle" : dto.VehicleType.Trim(),
            VehicleNumber = dto.VehicleNumber?.Trim()?.ToUpper(),
            Address = string.IsNullOrWhiteSpace(dto.Address) ? "Champawat Area" : dto.Address.Trim(),
            City = "Champawat",
            Pincode = "262523",
            ApprovalStatus = "Pending", // Admin must approve before rider can sign in!
            CreatedAt = DateTime.UtcNow
        };

        _context.Users.Add(user);
        await _context.SaveChangesAsync();

        return ApiResponse<UserDto>.Ok(MapToUserDto(user), "Application submitted successfully! Your account is under review by OM General Store Admin. You will be able to log in once your Driving License is verified.");
    }

    public async Task<ApiResponse<AuthResponseDto>> LoginAsync(LoginDto dto)
    {
        var input = dto.Email.Trim();
        var cleanInput = input.ToLower();
        var phoneDigits = new string(input.Where(char.IsDigit).ToArray());

        var users = await _context.Users.ToListAsync();
        var user = users.FirstOrDefault(u =>
            u.Email.Equals(cleanInput, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(u.Phone) && (
                u.Phone.Equals(input, StringComparison.OrdinalIgnoreCase) ||
                (phoneDigits.Length >= 10 && new string(u.Phone.Where(char.IsDigit).ToArray()).EndsWith(phoneDigits.Length >= 10 ? phoneDigits[^10..] : phoneDigits))
            ))
        );

        if (user == null || !BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash))
        {
            return ApiResponse<AuthResponseDto>.Fail("Invalid email/phone or password.");
        }

        // Delivery Partner Verification Check: Must be approved by Admin
        if (user.Role == "DeliveryBoy")
        {
            if (user.ApprovalStatus == "Pending")
            {
                return ApiResponse<AuthResponseDto>.Fail("Your delivery partner account is pending admin approval. OM General Store Admin will review your Driving License and verify your profile before you can log in.");
            }
            if (user.ApprovalStatus == "Rejected")
            {
                var reason = string.IsNullOrWhiteSpace(user.RejectionReason) ? "Documentation or verification incomplete" : user.RejectionReason;
                return ApiResponse<AuthResponseDto>.Fail($"Your delivery partner application was not approved. Reason: {reason}. Please contact store administrator.");
            }
        }

        var (token, expiresAt) = GenerateJwtToken(user);

        var response = new AuthResponseDto
        {
            Token = token,
            ExpiresAt = expiresAt,
            User = MapToUserDto(user)
        };

        return ApiResponse<AuthResponseDto>.Ok(response, "Login successful!");
    }

    // Quick-Commerce Mobile OTP Login / Signup (Blinkit / Zepto style)
    public async Task<ApiResponse<SendMobileOtpResponseDto>> SendMobileOtpAsync(SendMobileOtpDto dto)
    {
        var rawDigits = new string(dto.Phone.Where(char.IsDigit).ToArray());
        if (rawDigits.Length < 10)
        {
            return ApiResponse<SendMobileOtpResponseDto>.Fail("Please enter a valid 10-digit mobile number.");
        }

        var phone10 = rawDigits[^10..];
        var otp = Random.Shared.Next(1000, 9999).ToString();
        _mobileOtpCache[phone10] = (otp, DateTime.UtcNow.AddMinutes(10));

        // Persist into SQL Server database table dbo.UserLoginOtps
        _context.UserLoginOtps.Add(new UserLoginOtp
        {
            MobileNumber = phone10,
            Otp = otp,
            IsVerified = false,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            CreatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var users = await _context.Users.AsNoTracking().ToListAsync();
        // Customer OTP login MUST only check Customer accounts (never expose Staff/OrderManager/Admin profiles)
        var exists = users.Any(u =>
            u.Role == "Customer" &&
            !string.IsNullOrEmpty(u.Phone) &&
            new string(u.Phone.Where(char.IsDigit).ToArray()).EndsWith(phone10));

        // Send via SMS service (development logs to console / production calls SMS gateway)
        await _smsService.SendOtpSmsAsync(phone10, otp, "Customer Login / Signup");

        return ApiResponse<SendMobileOtpResponseDto>.Ok(new SendMobileOtpResponseDto
        {
            Phone = phone10,
            Otp = null, // Never expose OTP in API response; persisted in dbo.UserLoginOtps and sent via SMS
            IsNewUser = !exists,
            Message = $"OTP sent successfully to +91 {phone10}"
        }, $"OTP sent to +91 {phone10}");
    }

    public async Task<ApiResponse<AuthResponseDto>> VerifyMobileOtpAsync(VerifyMobileOtpDto dto)
    {
        var rawDigits = new string(dto.Phone.Where(char.IsDigit).ToArray());
        if (rawDigits.Length < 10)
        {
            return ApiResponse<AuthResponseDto>.Fail("Please enter a valid 10-digit mobile number.");
        }

        var phone10 = rawDigits[^10..];
        var (otpValid, otpError) = await VerifyAndConsumeMobileOtpAsync(phone10, dto.Otp.Trim());
        if (!otpValid)
        {
            return ApiResponse<AuthResponseDto>.Fail(otpError ?? "Invalid or expired OTP.");
        }

        // Find existing Customer account ONLY by phone (never log into Staff/OrderManager/Admin accounts via customer OTP)
        var users = await _context.Users.ToListAsync();
        var user = users.FirstOrDefault(u =>
            u.Role == "Customer" &&
            !string.IsNullOrEmpty(u.Phone) &&
            new string(u.Phone.Where(char.IsDigit).ToArray()).EndsWith(phone10));

        if (user == null)
        {
            // Auto-create new Customer account on the fly!
            var customerName = string.IsNullOrWhiteSpace(dto.Name) ? $"Customer {phone10[^4..]}" : dto.Name.Trim();
            var candidateEmail = $"{phone10}@dukan.local";
            if (users.Any(u => u.Email.Equals(candidateEmail, StringComparison.OrdinalIgnoreCase)))
            {
                candidateEmail = $"cust_{phone10}_{Random.Shared.Next(100, 999)}@dukan.local";
            }

            user = new User
            {
                Name = customerName,
                Email = candidateEmail,
                Phone = $"+91 {phone10}",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString("N")),
                Role = "Customer",
                Address = "G.I.C Chowk Area, Champawat",
                City = "Champawat",
                Pincode = "262523",
                CreatedAt = DateTime.UtcNow
            };

            _context.Users.Add(user);
            await _context.SaveChangesAsync();
        }
        else if (!string.IsNullOrWhiteSpace(dto.Name) && (string.IsNullOrWhiteSpace(user.Name) || user.Name.StartsWith("Customer ")))
        {
            user.Name = dto.Name.Trim();
            await _context.SaveChangesAsync();
        }

        // Delivery Partner Verification Check: Must be approved by Admin
        if (user.Role == "DeliveryBoy")
        {
            if (user.ApprovalStatus == "Pending")
            {
                return ApiResponse<AuthResponseDto>.Fail("Your delivery partner account is pending admin approval. OM General Store Admin will review your Driving License and verify your profile before you can log in.");
            }
            if (user.ApprovalStatus == "Rejected")
            {
                var reason = string.IsNullOrWhiteSpace(user.RejectionReason) ? "Documentation or verification incomplete" : user.RejectionReason;
                return ApiResponse<AuthResponseDto>.Fail($"Your delivery partner application was not approved. Reason: {reason}. Please contact store administrator.");
            }
        }

        var (token, expiresAt) = GenerateJwtToken(user);

        var response = new AuthResponseDto
        {
            Token = token,
            ExpiresAt = expiresAt,
            User = MapToUserDto(user)
        };

        return ApiResponse<AuthResponseDto>.Ok(response, "Login successful via Mobile OTP!");
    }

    public async Task<ApiResponse<UserDto>> GetProfileAsync(int userId)
    {
        var user = await _context.Users.FindAsync(userId);
        if (user == null)
        {
            return ApiResponse<UserDto>.Fail("User not found.");
        }

        return ApiResponse<UserDto>.Ok(MapToUserDto(user));
    }

    public async Task<ApiResponse<UserDto>> UpdateProfileAsync(int userId, UpdateProfileDto dto)
    {
        var user = await _context.Users.FindAsync(userId);
        if (user == null)
        {
            return ApiResponse<UserDto>.Fail("User not found.");
        }

        if (!string.IsNullOrWhiteSpace(dto.Name)) user.Name = dto.Name.Trim();
        if (!string.IsNullOrWhiteSpace(dto.Phone)) user.Phone = dto.Phone.Trim();
        if (dto.Address != null) user.Address = dto.Address.Trim();
        if (dto.City != null) user.City = dto.City.Trim();
        if (dto.Pincode != null) user.Pincode = dto.Pincode.Trim();
        if (!string.IsNullOrEmpty(dto.ProfileImageUrl))
        {
            user.ProfileImageUrl = dto.ProfileImageUrl.Trim();
        }

        await _context.SaveChangesAsync();

        return ApiResponse<UserDto>.Ok(MapToUserDto(user), "Profile updated successfully!");
    }

    private (string Token, DateTime ExpiresAt) GenerateJwtToken(User user)
    {
        var jwtSettings = _config.GetSection("JwtSettings");
        var secretKey = jwtSettings["Key"] ?? "Dukan_Super_Secret_Fallback_Key_1234567890!";
        var issuer = jwtSettings["Issuer"] ?? "DukanAPI";
        var audience = jwtSettings["Audience"] ?? "DukanClient";
        var expiryDays = int.TryParse(jwtSettings["ExpiryDays"], out var days) ? days : 7;

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)) { KeyId = "dukan-jwt-key" };
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var expiresAt = DateTime.UtcNow.AddDays(expiryDays);

        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Name),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Role, user.Role)
        };

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = expiresAt,
            Issuer = issuer,
            Audience = audience,
            SigningCredentials = creds
        };

        var tokenHandler = new JwtSecurityTokenHandler();
        var token = tokenHandler.CreateToken(tokenDescriptor);

        return (tokenHandler.WriteToken(token), expiresAt);
    }

    private async Task<(bool IsValid, string? ErrorMessage)> VerifyAndConsumeMobileOtpAsync(string phone10, string inputOtp)
    {
        if (string.IsNullOrWhiteSpace(inputOtp))
        {
            return (false, "Please enter the 4-digit OTP.");
        }

        var now = DateTime.UtcNow;
        var latestDbOtp = await _context.UserLoginOtps
            .Where(o => o.MobileNumber == phone10 && !o.IsVerified)
            .OrderByDescending(o => o.Id)
            .FirstOrDefaultAsync();

        if (_mobileOtpCache.TryGetValue(phone10, out var cached) && now <= cached.ExpiresAt)
        {
            if (cached.Otp != inputOtp)
            {
                return (false, "Invalid OTP. Please check the code and try again.");
            }
        }
        else
        {
            if (latestDbOtp == null || now > latestDbOtp.ExpiresAt)
            {
                return (false, "OTP expired or not found. Please request a new OTP.");
            }

            if (latestDbOtp.Otp != inputOtp)
            {
                return (false, "Invalid OTP. Please check the code and try again.");
            }
        }

        _mobileOtpCache.TryRemove(phone10, out _);

        if (latestDbOtp != null && latestDbOtp.Otp == inputOtp)
        {
            latestDbOtp.IsVerified = true;
            latestDbOtp.VerifiedAt = now;
            await _context.SaveChangesAsync();
        }

        return (true, null);
    }

    private static UserDto MapToUserDto(User user)
    {
        return new UserDto
        {
            Id = user.Id,
            Name = user.Name,
            Email = user.Email,
            Phone = user.Phone,
            Address = user.Address,
            City = user.City,
            Pincode = user.Pincode,
            Role = user.Role,
            ProfileImageUrl = user.ProfileImageUrl,
            CreatedAt = user.CreatedAt,
            DrivingLicense = user.DrivingLicense,
            DrivingLicenseUrl = user.DrivingLicenseUrl,
            AadharCardNumber = user.AadharCardNumber,
            AadharCardUrl = user.AadharCardUrl,
            VehicleType = user.VehicleType,
            VehicleNumber = user.VehicleNumber,
            ApprovalStatus = user.ApprovalStatus ?? "Approved",
            ApprovedAt = user.ApprovedAt,
            ApprovedBy = user.ApprovedBy,
            RejectionReason = user.RejectionReason
        };
    }
}
