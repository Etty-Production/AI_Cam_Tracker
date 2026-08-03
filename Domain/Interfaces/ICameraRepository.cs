using System.Collections.Generic;
using System.Threading.Tasks;
using RTSP.Domain.Entities;

namespace RTSP.Domain.Interfaces;

public interface ICameraRepository
{
    Task<IEnumerable<Camera>> GetAllAsync();
    Task<Camera> AddAsync(Camera camera);
    Task UpdateAsync(Camera camera);
    Task DeleteAsync(int id);
}
