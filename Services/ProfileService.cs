using Nexa.Data.Repositories.Interfaces;
using Nexa.Services.Interfaces;
using Nexa.Services.Models;
using SkiaSharp;

namespace Nexa.Services;

public class ProfileService : IProfileService
{
    private const long MaximumPhotoInputBytes = 5 * 1024 * 1024;
    private const int MaximumPhotoPixels = 16_000_000;
    private const int PhotoMaximumDimension = 320;

    private readonly IUserAdministrationRepository _repository;
    private readonly IPasswordService _passwordService;
    private readonly IAuditService _auditService;

    public ProfileService(
        IUserAdministrationRepository repository,
        IPasswordService passwordService,
        IAuditService auditService)
    {
        _repository = repository;
        _passwordService = passwordService;
        _auditService = auditService;
    }

    public async Task<ServiceResult<PersonalProfileDto>> GetProfileAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var user = await _repository.GetUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return ServiceResult<PersonalProfileDto>.Failure("El usuario no existe.");
        }

        return ServiceResult<PersonalProfileDto>.Success(new PersonalProfileDto
        {
            FullName = user.FullName,
            Username = user.Username,
            Email = user.Email,
            HasProfilePhoto = user.ProfilePhoto is { Length: > 0 },
            ProfilePhotoHorizontalPosition = user.ProfilePhotoHorizontalPosition,
            ProfilePhotoVerticalPosition = user.ProfilePhotoVerticalPosition,
            ProfilePhotoZoom = user.ProfilePhotoZoom
        });
    }

    public async Task<ServiceResult> ChangeEmailAsync(
        Guid userId,
        string newEmail,
        string currentPassword,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var user = await _repository.GetUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return ServiceResult.Failure("El usuario no existe.");
        }

        if (!_passwordService.VerifyPassword(currentPassword, user.PasswordHash))
        {
            return ServiceResult.Failure("La contraseña actual no es correcta.");
        }

        var email = newEmail.Trim();
        if (string.IsNullOrWhiteSpace(email) || email.Length > 150 || !IsValidEmail(email))
        {
            return ServiceResult.Failure("Ingresa un correo electrónico válido.");
        }

        var normalizedEmail = email.ToUpperInvariant();
        if (normalizedEmail == user.NormalizedEmail)
        {
            return ServiceResult.Failure("El correo indicado ya es el correo actual.");
        }

        if (await _repository.ExistsByNormalizedEmailAsync(normalizedEmail, user.Id, cancellationToken))
        {
            return ServiceResult.Failure("Ese correo electrónico ya está registrado.");
        }

        user.Email = email;
        user.NormalizedEmail = normalizedEmail;
        await _repository.SaveChangesAsync(cancellationToken);

        await _auditService.LogAsync(
            action: "PROFILE_EMAIL_CHANGED",
            entity: "User",
            details: "El usuario actualizó su correo electrónico.",
            performedByUserId: user.Id,
            ipAddress: ipAddress,
            cancellationToken: cancellationToken);

        return ServiceResult.Success();
    }

    public async Task<ServiceResult> ChangePasswordAsync(
        Guid userId,
        string currentPassword,
        string newPassword,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var user = await _repository.GetUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return ServiceResult.Failure("El usuario no existe.");
        }

        if (!_passwordService.VerifyPassword(currentPassword, user.PasswordHash))
        {
            return ServiceResult.Failure("La contraseña actual no es correcta.");
        }

        if (_passwordService.VerifyPassword(newPassword, user.PasswordHash))
        {
            return ServiceResult.Failure("La nueva contraseña debe ser diferente de la actual.");
        }

        user.PasswordHash = _passwordService.HashPassword(newPassword);
        await _repository.SaveChangesAsync(cancellationToken);

        await _auditService.LogAsync(
            action: "PROFILE_PASSWORD_CHANGED",
            entity: "User",
            details: "El usuario actualizó su contraseña.",
            performedByUserId: user.Id,
            ipAddress: ipAddress,
            cancellationToken: cancellationToken);

        return ServiceResult.Success();
    }

    public async Task<ServiceResult> ChangePhotoAsync(
        Guid userId,
        Stream? photoStream,
        long photoLength,
        int horizontalPosition,
        int verticalPosition,
        decimal zoom,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        if (horizontalPosition is < 0 or > 100 || verticalPosition is < 0 or > 100)
        {
            return ServiceResult.Failure("El encuadre no es válido.");
        }

        if (zoom is < 1m or > 3m)
        {
            return ServiceResult.Failure("El zoom no es válido.");
        }

        var user = await _repository.GetUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return ServiceResult.Failure("El usuario no existe.");
        }

        if (photoStream is not null)
        {
            if (photoLength is <= 0 or > MaximumPhotoInputBytes)
            {
                return ServiceResult.Failure("La foto debe pesar como máximo 5 MB.");
            }

            byte[] sourceBytes;
            await using (var input = new MemoryStream())
            {
                await photoStream.CopyToAsync(input, cancellationToken);
                sourceBytes = input.ToArray();
            }

            using var codec = OpenCodec(sourceBytes);
            if (codec is null)
            {
                return ServiceResult.Failure("Selecciona una imagen JPG, PNG o WEBP válida.");
            }

            if (codec.Info.Width <= 0
                || codec.Info.Height <= 0
                || (long)codec.Info.Width * codec.Info.Height > MaximumPhotoPixels
                || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp))
            {
                return ServiceResult.Failure("Selecciona una imagen JPG, PNG o WEBP válida de hasta 4.000 x 4.000 px.");
            }

            using var image = DecodeOriented(codec);
            if (image is null)
            {
                return ServiceResult.Failure("La imagen está dañada o no puede procesarse.");
            }

            var sourcePhoto = EncodeJpeg(image, 85);

            user.ProfilePhoto = sourcePhoto;
        }
        else if (user.ProfilePhoto is not { Length: > 0 })
        {
            return ServiceResult.Failure("Selecciona una foto de perfil.");
        }

        user.ProfilePhotoHorizontalPosition = horizontalPosition;
        user.ProfilePhotoVerticalPosition = verticalPosition;
        user.ProfilePhotoZoom = zoom;
        await _repository.SaveChangesAsync(cancellationToken);

        await _auditService.LogAsync(
            action: "PROFILE_PHOTO_CHANGED",
            entity: "User",
            details: "El usuario actualizó su foto de perfil.",
            performedByUserId: user.Id,
            ipAddress: ipAddress,
            cancellationToken: cancellationToken);

        return ServiceResult.Success();
    }

    public async Task<byte[]?> GetPhotoAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _repository.GetUserByIdAsync(userId, cancellationToken);
        if (user?.ProfilePhoto is not { Length: > 0 } source)
        {
            return null;
        }

        return RenderCroppedPhoto(
            source,
            user.ProfilePhotoHorizontalPosition,
            user.ProfilePhotoVerticalPosition,
            user.ProfilePhotoZoom);
    }

    public async Task<byte[]?> GetPhotoSourceAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _repository.GetUserByIdAsync(userId, cancellationToken);
        return user?.ProfilePhoto;
    }

    private static byte[] RenderCroppedPhoto(byte[] source, int horizontalPosition, int verticalPosition, decimal zoom)
    {
        using var codec = OpenCodec(source);
        using var image = codec is null ? null : DecodeOriented(codec);
        if (image is null)
        {
            throw new InvalidOperationException("La foto de perfil guardada no puede decodificarse.");
        }

        var baseScale = Math.Max(
            (double)PhotoMaximumDimension / image.Width,
            (double)PhotoMaximumDimension / image.Height);
        var scale = baseScale * (double)Math.Clamp(zoom, 1m, 3m);
        var resizedWidth = Math.Max(PhotoMaximumDimension, (int)Math.Ceiling(image.Width * scale));
        var resizedHeight = Math.Max(PhotoMaximumDimension, (int)Math.Ceiling(image.Height * scale));

        var cropX = Math.Clamp(
            (int)Math.Round((resizedWidth - PhotoMaximumDimension) * (horizontalPosition / 100d), MidpointRounding.AwayFromZero),
            0,
            Math.Max(0, resizedWidth - PhotoMaximumDimension));
        var cropY = Math.Clamp(
            (int)Math.Round((resizedHeight - PhotoMaximumDimension) * (verticalPosition / 100d), MidpointRounding.AwayFromZero),
            0,
            Math.Max(0, resizedHeight - PhotoMaximumDimension));

        // Redimensionar y recortar en un solo paso: la imagen escalada se dibuja
        // desplazada sobre un lienzo del tamaño final.
        using var surface = SKSurface.Create(new SKImageInfo(PhotoMaximumDimension, PhotoMaximumDimension, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.DrawImage(image, SKRect.Create(-cropX, -cropY, resizedWidth, resizedHeight), Sampling);

        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, 70);
        return data.ToArray();
    }

    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private static SKCodec? OpenCodec(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        // SKData copia los bytes, así el códec no depende del arreglo original.
        using var data = SKData.CreateCopy(bytes);
        return SKCodec.Create(data);
    }

    /// <summary>
    /// Decodifica la imagen y aplica la orientación EXIF (las fotos de celular
    /// suelen venir giradas). Devuelve null si la imagen está dañada.
    /// </summary>
    private static SKImage? DecodeOriented(SKCodec codec)
    {
        var width = codec.Info.Width;
        var height = codec.Info.Height;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            return null;
        }

        var origin = codec.EncodedOrigin;
        var swaps = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var outWidth = swaps ? height : width;
        var outHeight = swaps ? width : height;

        // x' = ScaleX·x + SkewX·y + TransX ; y' = SkewY·x + ScaleY·y + TransY
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),
            _ => SKMatrix.Identity,
        };

        using var surface = SKSurface.Create(new SKImageInfo(outWidth, outHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null)
        {
            return null;
        }

        var canvas = surface.Canvas;
        // JPEG no tiene transparencia: el fondo de un PNG transparente queda blanco.
        canvas.Clear(SKColors.White);
        canvas.SetMatrix(matrix);
        using (var decoded = SKImage.FromBitmap(bitmap))
        {
            canvas.DrawImage(decoded, 0, 0, SKSamplingOptions.Default);
        }
        canvas.ResetMatrix();
        return surface.Snapshot();
    }

    private static byte[] EncodeJpeg(SKImage image, int quality)
    {
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    private static bool IsValidEmail(string email)
    {
        try
        {
            _ = new System.Net.Mail.MailAddress(email);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
